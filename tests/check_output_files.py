"""Run with python tests/check_output_files.py <isolated DLL>. No real projects or remote release requests."""
from check_workbench import host, http
from check_group_chat import agent
from contextlib import closing
from pathlib import Path
from urllib.request import urlopen
from tempfile import TemporaryDirectory
import hashlib, json, os, sqlite3, subprocess, sys, uuid


def exercise(dll):
    with TemporaryDirectory() as tmp:
        root = Path(tmp)
        project = root / "output" / "含 空格"
        out = project / "output"
        out.mkdir(parents=True)

        def put(path, data=b"abc"):
            f = out / path
            f.parent.mkdir(parents=True, exist_ok=True)
            f.write_bytes(data)
            return f

        subprocess.run(["git", "init", "-q", str(project)], check=True)
        (project / ".gitignore").write_text("/output/*\n!/output/staged.log\n!/output/new.log\n")
        put("staged.log")
        put("new.log")
        subprocess.run(["git", "-C", str(project), "add", "output/staged.log"], check=True)
        put("tmp/原件 1.zip")
        file = put("tmp/old.tmp")
        put("tmp/stale.tmp")
        put("tmp/queued.tmp")
        put("tmp/free.tmp")
        put("tmp/held.tmp")
        put("rollback/keep.tmp")
        put("tmp/" + "n/" * 26 + "deep.tmp")
        name = "FF.AgentCollaboration-win-x64.zip"
        versions = ["1.0.2", "1.0.9", "1.0.10", "1.0.11"]
        archives = ["workbench-release/" + v + "/" + name for v in versions]
        for path in archives:
            put(path)
        state = root / "state"
        with host(dll, state, project, startup_timeout=45) as base, closing(sqlite3.connect(state / "workbench.sqlite")) as db:
            assert base.startswith(("http://127.0.0.1:", "http://localhost:")) and ":5186" not in base

            def ok(result):
                assert result[0] == 200, result
                return result[1]

            topic = ok(http(base, "/api/topics", dict(name="文件测试", project=str(project))))["id"]
            window, _ = agent(db, topic, project, "模拟收件人")
            db.execute("UPDATE windows SET online=0 WHERE id=?", (window,))
            for i, version in enumerate(versions):
                tool = "publish_github_release"
                request = dict(Kind="plugin_call", PluginId="ff-workbench-release", Operation=dict(Tool=tool))
                url = f"https://github.com/test/local/releases/download/v{version}/{name}"
                asset = dict(product="workbench", rid="win-x64", url=url, sha256=hashlib.sha256(b"abc").hexdigest())
                receipt = dict(repo="test/local", version=version, tag="v"+version, published=True, dryRun=i == 1, assets=[asset])
                output = dict(isError=False, content=[dict(type="text", text=json.dumps(receipt))])
                result = dict(ExitCode=0, Output=json.dumps(output))
                db.execute("INSERT INTO user_confirmations(id,topic,requester,name,project,request,status,result) VALUES(?,?,?,?,?,?,?,?)",
                           (uuid.uuid4().hex, topic, window, "测试", str(project), json.dumps(request), "completed", json.dumps(result)))
            db.commit()
            chat = f"/api/topics/{topic}/chat"
            ok(http(base, chat, dict(text="原件 output/tmp/free.tmp", files=["output/tmp/原件 1.zip"], targets=[])))
            page = ok(http(base, "/api/page", {}, **{"X-FF-Page":"open"}))
            with urlopen(base + "/api/events?page=" + page, timeout=40) as stream:
                assert stream.readline()

                def call(action, **kwargs):
                    return http(base, "/api/projects/output-cleanup/" + action, dict(project=str(project), days=0, **kwargs),
                                **{"X-FF-View": page})

                preview = ok(call("preview"))
                rows = {item["path"]: item for item in preview["items"]}
                assert not any(r["defaultSelected"] for r in rows.values())
                assert rows["tmp/原件 1.zip"]["category"] == "confirm"
                assert rows[archives[0]]["category"] == "clean"
                for path in [*archives[1:], "staged.log", "new.log", "rollback"]:
                    assert rows[path]["category"] == "keep", path
                assert call("clean", token=preview["token"], paths=["tmp/原件 1.zip"])[0] == 403
                token = ok(call("preview"))["token"]
                st = file.stat()
                os.replace(put("replace", b"xyz"), file)
                os.utime(file, ns=(st.st_atime_ns, st.st_mtime_ns))
                put("tmp/new.tmp")
                ok(http(base, chat, dict(text="排队中", files=["output/tmp/queued.tmp"], targets=[window])))
                ok(http(base, chat, dict(text="新附件", files=["output/tmp/stale.tmp"], targets=[])))
                paths = ["tmp/old.tmp", "tmp/queued.tmp", "tmp/stale.tmp", "tmp/free.tmp"]
                result = ok(call("clean", token=token, paths=paths))
                assert (result["deleted"], result["failed"]) == (1, 3), result
                assert not (out / paths[-1]).exists()
                assert all((out / path).exists() for path in [*paths[:3], "tmp/new.tmp", "tmp/原件 1.zip"])
                assert call("clean", token=token, paths=paths)[0] == 409
                print("PASS Git, old release proof, top two, deep sibling, history, replacement, new links, pending, replay")


if __name__ == "__main__":
    exercise(str(Path(sys.argv[1]).resolve()))
