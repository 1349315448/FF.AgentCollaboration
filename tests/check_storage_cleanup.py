"""Verify cache cleaning and history clearing using disposable workbench data."""
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import time
from urllib.request import Request, urlopen
from uuid import uuid4

from check_group_chat import agent, host, http


def put_file(path, data=b"fixture"):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)
    return path


def upload(base, route, data):
    boundary = "fixture" + uuid4().hex
    body = (f'--{boundary}\r\nContent-Disposition: form-data; name="message"\r\n\r\n'
            '{"text":"上传尚未写入消息记录"}'
            f'\r\n--{boundary}\r\nContent-Disposition: form-data; name="file"; filename="race.txt"\r\n'
            'Content-Type: text/plain\r\n\r\n').encode() + data + f"\r\n--{boundary}--\r\n".encode()
    request = Request(base + route, body, {"Content-Type": f"multipart/form-data; boundary={boundary}"}, method="POST")
    with urlopen(request, timeout=12) as response:
        return json.load(response)["id"]


def verify(candidate, out):
    with tempfile.TemporaryDirectory(prefix="case-", dir=out) as folder:
        case = Path(folder)
        state, project = case / "state", case / "project"
        project.mkdir()
        with host(candidate, state, project, startup_timeout=40) as base, closing(sqlite3.connect(state / "workbench.sqlite")) as db:
            status, topic = http(base, "/api/topics", {"name": "清理隔离验收", "project": str(project)})
            assert status == 200, topic
            topic = topic["id"]
            chat = f"/api/topics/{topic}/chat"
            cache = "/api/settings/cache"
            logs = "/api/settings/logs/cleanup"
            def open_page():
                return {"X-FF-View": http(base, "/api/page", {}, **{"X-FF-Page": "open"})[1]}

            stale = open_page()
            view = open_page()
            receiver, grant = agent(db, topic, project, "在途收件人")
            db.commit()
            assert http(base, cache)[0] == 403
            assert http(base, cache + "/cleanup", {})[0] == 403
            assert http(base, cache, **stale)[0] == 403
            assert http(base, cache + "/cleanup", {}, **stale)[0] == 409
            assert http(base, cache, **{"X-FF-View": uuid4().hex})[0] == 403
            assert http(base, cache + "/cleanup", {}, **dict(view, **{"X-FF-Window-Grant": grant}))[0] == 403
            assert http(base, cache, **dict(view, **{"X-FF-Window-Grant": grant}))[0] == 403

            handoffs, uploads = state / "handoffs", state / "chat-uploads"
            def handoff(data=b"fixture"):
                return put_file(handoffs / (uuid4().hex + ".md"), data)

            def post(files, text="文件仍有群聊引用", age=0, post_id=None):
                post_id = post_id or uuid4().hex
                db.execute("""INSERT INTO chat_post(id,topic,source,sender,project,body,files,created_at)
                              VALUES(?,?,'workbench-user','验证',?,?,?,datetime('now',?))""",
                           (post_id, topic, str(project), text, json.dumps([str(f) for f in files]), f"-{age} days"))
                return post_id

            def stats(files, directories, byte_size, cleanup=False):
                response = http(base, cache + "/cleanup", {}, **view) if cleanup else http(base, cache, **view)
                assert response == (200, dict(files=files, directories=directories, bytes=byte_size, skipped=0)), response

            orphan_doc = handoff(b"abc")
            orphan_batch = uploads / uuid4().hex
            orphan_file = put_file(orphan_batch / "00-left.txt", b"01234")
            loose = put_file(uploads / "loose.tmp", b"xy")
            (uploads / uuid4().hex).mkdir()
            shared_batch = uploads / uuid4().hex
            shared = put_file(shared_batch / "00-reference.txt")
            sibling = put_file(shared_batch / "01-orphan.txt", b"z")
            expired = put_file(uploads / uuid4().hex / "00-old.txt", b"defg")
            post([shared], "群聊引用")
            post([expired], "旧附件", age=40)
            in_flight_doc = handoff()
            in_flight_attachment = put_file(uploads / uuid4().hex / "00-writing.txt")
            writing = uuid4().hex
            db.execute("""INSERT INTO inbox(id,source,target,sender,text,files,document,state,document_ref,topic_id,created_at)
                          VALUES(?,'workbench-user',?,'验证','投递中',?,1,'writing',?,?,datetime('now','-40 days'))""",
                       (writing, receiver, json.dumps([str(in_flight_attachment)]), in_flight_doc.stem, topic))
            protected_post = post([], "在途群聊项", age=40)
            db.execute("INSERT INTO chat_delivery(id,post,topic,target,name) VALUES(?,?,?,?,?)",
                       (writing, protected_post, topic, receiver, "在途收件人"))
            archive = Path(db.execute("SELECT folder FROM topics WHERE id=?", (topic,)).fetchone()[0])
            others = [put_file(handoffs / "notes.md"), put_file(archive / (uuid4().hex + ".md")),
                      put_file(project / ".ff-acp-knowledge" / "notes.md"),
                      put_file(project / ".codex" / "sessions" / "day.jsonl"),
                      put_file(project / ".attachments" / "record.png"),
                      put_file(project / "output" / "bundle.zip")]
            external = case / "elsewhere"
            external_file = put_file(external / "00-target.txt")
            link = uploads / uuid4().hex
            if os.name == "nt":
                subprocess.run(["cmd.exe", "/d", "/c", "mklink", "/J", str(link), str(external)],
                               check=True, capture_output=True)
            else:
                link.symlink_to(external, target_is_directory=True)
            db.commit()

            stats(4, 2, 11)
            stats(4, 2, 11, cleanup=True)
            assert not any(f.exists() for f in [orphan_doc, orphan_file, loose, sibling, orphan_batch])
            assert all(f.is_file() for f in [*others, external_file, shared, expired, in_flight_doc, in_flight_attachment])
            stats(0, 0, 0)
            status, result = http(base, logs, {"days": 30}, **view)
            assert status == 200 and result["deleted"] == 1 and result["files"] == 0 and expired.is_file(), result
            assert db.execute("SELECT state FROM inbox WHERE id=?", (writing,)).fetchone() == ("writing",)
            stats(1, 1, 4)
            stats(1, 1, 4, cleanup=True)
            assert not expired.exists()

            # An explicit directory configuration must not broaden cleanup into protected storage.
            for area in [archive, project / ".ff-acp-knowledge", project / ".attachments", project / "output",
                         project / ".codex" / "sessions"]:
                marker = put_file(area / (uuid4().hex + ".md"))
                db.execute("UPDATE settings SET value=? WHERE key='handoffs'", (str(area),))
                db.commit()
                stats(0, 0, 0, cleanup=True)
                assert marker.is_file()
            db.execute("UPDATE settings SET value=? WHERE key='handoffs'", (str(handoffs),))
            db.commit()

            # Stall the database commit while the real multipart upload creates its file.
            with ThreadPoolExecutor(max_workers=1) as pool:
                db.execute("BEGIN IMMEDIATE")
                future = pool.submit(upload, base, chat, b"precommit input")
                try:
                    deadline = time.monotonic() + 6
                    while not list(uploads.glob("*/00-race.txt")) and time.monotonic() < deadline:
                        time.sleep(.03)
                    staged, = list(uploads.glob("*/00-race.txt"))
                    stats(0, 0, 0)
                    assert staged.exists() and not future.done()
                finally:
                    db.rollback()
                uploaded_id = future.result(timeout=12)
            assert staged.read_bytes() == b"precommit input"
            assert uploaded_id == staged.parent.name
            stats(0, 0, 0, cleanup=True)
            assert staged.is_file()
            print("PASS protected refs, writing, exact totals, legacy cleanup, upload before commit, links and page authorization")

            for width, height in [(1280, 800), (390, 844), (375, 667)]:
                removable = put_file(uploads / f"orphan-{width}.tmp", b"four")
                from_history = put_file(uploads / uuid4().hex / "00-removed-message.txt", b"seven!!")
                post([from_history], "要清理的群聊记录")
                db.commit()
                subprocess.run(["node", Path(__file__).with_suffix(".cjs"), base, out, str(width), str(height)],
                               check=True, timeout=65)
                assert not removable.exists() and not from_history.exists()
                assert all(f.is_file() for f in [*others, external_file, in_flight_doc, in_flight_attachment])
            if os.name == "nt":
                os.rmdir(link)


if __name__ == "__main__":
    evidence = Path(sys.argv[2]).resolve()
    evidence.mkdir(parents=True, exist_ok=True)
    verify(Path(sys.argv[1]).resolve(), evidence)
