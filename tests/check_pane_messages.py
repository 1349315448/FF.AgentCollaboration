"""Exercise the pane composer upload endpoint with an isolated workbench and project."""
import json
import sqlite3
import subprocess
import sys
import tempfile
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from uuid import uuid4

from check_group_chat import agent
from check_workbench import host, http


def send(url, key, files, text="pane message"):
    boundary = uuid4().hex
    body = bytearray()
    for name, filename, content in [("id", None, key.encode()), ("text", None, text.encode()),
                                    *(("files", name, data) for name, data in files)]:
        disposition = f'Content-Disposition: form-data; name="{name}"'
        if filename:
            disposition += f'; filename="{filename}"'
        body.extend(f"--{boundary}\r\n{disposition}\r\n\r\n".encode())
        body.extend(content + b"\r\n")
    body.extend(f"--{boundary}--\r\n".encode())
    req = Request(url, data=body, headers={"Content-Type": f"multipart/form-data; boundary={boundary}"})
    try:
        with urlopen(req) as response:
            return response.status, json.load(response)
    except HTTPError as error:
        return error.code, error.read()


def verify(exe, case):
    project, state = case / "repo", case / "state"
    project.mkdir()
    subprocess.run(["git", "init", "--quiet", str(project)], check=True)
    with host(exe, state, project) as base, closing(sqlite3.connect(state / "workbench.sqlite")) as db:
        _, topic = http(base, "/api/topics", {"project": str(project), "name": "Files"}, "POST")
        window, _ = agent(db, topic["id"], project, "Editor")
        db.commit()
        url = f"{base}/api/windows/{window}/messages"
        key = uuid4().hex
        size = 20 * 1024**2
        def rows():
            return db.execute("SELECT id,files FROM inbox WHERE target=?", (window,)).fetchall()

        configured = http(base, "/api/knowledge/project", {"project": str(project), "mode": "local_only"}, "PUT")
        assert configured[0] == 200, configured
        result = send(url, key, [("photo.png", b"image"), ("notes.md", b"first"), ("notes.md", b"second"), ("exact.bin", bytes(size))])
        assert result == (200, {"id": key}), result
        paths = [Path(p) for p in json.loads(rows()[0][1])]
        assert all(p.is_relative_to(project / ".ff-acp-knowledge" / "topics") and ".attachments" in p.parts for p in paths)
        assert paths[0].parent.name == "images" and paths[0].read_bytes() == b"image"
        assert [p.read_bytes() for p in paths[1:3]] == [b"first", b"second"]
        assert paths[-1].stat().st_size == size
        assert send(url, key, [("notes.md", b"again")])[0] == 200
        assert send(url, uuid4().hex, [("big.bin", bytes(size + 1))])[0] in (400, 413)
        assert send(url, uuid4().hex, [("good.txt", b"ok"), ("../escape", b"bad")])[0] == 400
        assert len(rows()) == 1
        assert set(project.rglob("*.bin")) == {paths[-1]}
        assert not list(project.rglob("*good.txt"))
        with ThreadPoolExecutor(2) as pool:
            duplicate = uuid4().hex
            assert list(pool.map(lambda _: send(url, duplicate, [("same.txt", b"abc")])[0], range(2))) == [200, 200]
        assert len(rows()) == 2 and len(list(project.rglob("*same.txt"))) == 1
        assert db.execute("SELECT count(*) FROM chat_post").fetchone()[0] == 0
        assert http(base, f"/api/topics/{topic['id']}/chat") == (200, [])
        assert http(base, "/api/knowledge/project", {"project": str(project), "mode": "disabled"}, "PUT")[0] == 200
        assert send(url, uuid4().hex, [("local.txt", b"local")])[0] == 200
        assert len(list((state / "records" / topic["id"] / window).rglob("*local.txt"))) == 1
        print("PASS pane-only routing, grouped files, exact size limit, rollback, retries, concurrent sends and disabled knowledge")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="ff-pane-files-") as temp:
        verify(Path(sys.argv[1]).resolve(), Path(temp))
