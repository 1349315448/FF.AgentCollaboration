"""Launch a mock Cursor editor and exercise the normal browser pane on Windows."""
import os
import sqlite3
import subprocess
import sys
import tempfile
from pathlib import Path
from contextlib import closing
from uuid import uuid4
from unittest.mock import patch

from check_workbench import host, http


def verify(exe, case):
    project = case / "project"
    project.mkdir()
    (project / "native-prompt.fixture").write_text("cursor")
    (project / "mode.txt").write_text("submit")
    fixture = case / "agent.exe"
    tests = Path(__file__).resolve().parent
    compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework/v4.0.30319/csc.exe"
    subprocess.run([compiler, "/nologo", "/utf8output", "/codepage:65001", "/main:TopicTerminalFixture",
                    "/out:" + str(fixture), tests / "TopicTerminalFixture.cs", tests / "WorkbenchEngineFixture.cs"], check=True)
    with patch.dict(os.environ, FF_CURSOR_EXE=str(fixture)), host(exe, case / "state", project) as base:
        code, topic = http(base, "/api/topics", {"project": str(project), "name":"Pane verification"}, "POST")
        assert code == 200, topic
        other = case / "other"
        other.mkdir()
        for folder in (other,project):
            assert http(base,"/api/project",{"path":str(folder)},"PUT")[0] == 200
        code, external = http(base,"/api/topics",{"project":str(other),"name":"回归协作组"})
        assert code == 200, external
        with closing(sqlite3.connect(case / "state" / "workbench.sqlite")) as db:
            db.executemany("INSERT INTO windows(id,name,topic_id,project,engine) VALUES(?,?,?,?,?)",
                           [(uuid4().hex, f"开发成员{i:02}", topic["id"], str(project), "codex") for i in range(12)])
            db.execute("INSERT INTO windows(id,name,topic_id,project,engine) VALUES(?,?,?,?,?)",
                       (uuid4().hex,"跨组成员",external["id"],str(other),"codex"))
            for owner, name in [(topic, "运维-Codebuddy"), (external, "外组协作者")]:
                remote = uuid4().hex
                db.execute("""INSERT INTO fed_remote(id,window_id,endpoint,pin,provider,claim,purpose,name,agent,status)
                           VALUES(?,?,'https://127.0.0.1:1',?,?,?,'顺序验证','测试节点',?,'approved')""",
                           (remote,uuid4().hex,"a"*64,uuid4().hex,uuid4().hex,name))
                db.execute("INSERT INTO fed_remote_topic VALUES(?,?)",(remote,owner["id"]))
            db.commit()
        flags = ["--cursor-chat-receipt"] if "--cursor-chat-receipt" in sys.argv else []
        subprocess.run(["node", tests / "check_pane_composer.cjs", base, project, topic["id"], *flags], timeout=115, check=True)


if __name__ == "__main__":
    fixtures = Path(__file__).resolve().parents[1] / "bin"
    fixtures.mkdir(exist_ok=True)
    # The attachment test needs a project the workbench host can write to under the sandbox.
    with tempfile.TemporaryDirectory(dir=fixtures, prefix="ff-pane-ui-") as tmp:
        verify(Path(sys.argv[1]).resolve(), Path(tmp))
