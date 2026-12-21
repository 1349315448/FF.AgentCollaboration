"""Run the shipped CLI and resume an archived Codex fixture in a fresh local workbench."""
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
import hashlib
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import time
from unittest.mock import patch
from urllib.parse import urlsplit
from uuid import uuid4

from check_workbench import host, http
from check_group_chat import agent


def run_cli(exe, base, key, args, code=0, body=None):
    entry = ["dotnet", exe] if exe.suffix == ".dll" else [exe]
    run = subprocess.run([*entry, "agent", *args], text=True, encoding="utf8", capture_output=True, timeout=25,
                         input=body, env=dict(os.environ, FF_P0_WINDOW_GRANT=key, FF_AGENT_PORT=str(urlsplit(base).port)))
    assert run.returncode == code, (args, run.returncode, run.stdout, run.stderr)
    return json.loads(run.stderr if code else run.stdout)


def verify_skill_commands(exe, case):
    project, state = case / "source", case / "state"
    project.mkdir(parents=True)
    with host(exe, state, project) as base, closing(sqlite3.connect(state / "workbench.sqlite")) as db:
        def cli(key, args, code=0, body=None):
            return run_cli(exe, base, key, args, code, body)

        commands = cli("", ["--help"])["commands"]
        assert len(set(commands)) == len(commands)
        assert {"list-windows","send-to-agent","receive-message","read-collaboration-skill","read-development-skill",
                "report-task-status","request-user-confirmation","finish-topic"} <= set(commands)
        for command in commands:
            assert cli("", [command,"--help"])["name"] == command
        for command in ("read-collaboration-skill","read-development-skill"):
            help_schema = cli("", [command,"--help"])["inputSchema"]
            assert help_schema["properties"]["topic"]["type"] == "string"
            assert "topic" not in help_schema.get("required", [])

        topic = http(base, "/api/topics", {"name":"读取手册","project":str(project)})[1]["id"]
        _, grant = agent(db, topic, project, "文档读取")
        db.commit()
        deployed = exe.parent / "plugins/skills"
        for command, skill, args in (
            ("read-collaboration-skill","ff-agent-collab",[]),
            ("read-development-skill","ff-code-review",["--kind","review"]),
        ):
            root = deployed / skill
            assert cli(grant, [command,*args])["text"].splitlines() == (root/"SKILL.md").read_text("utf8").splitlines()
            for reference in (root/"references").glob("*.md"):
                result = cli(grant, [command,*args,"--topic",reference.stem])
                assert result["text"].splitlines() == reference.read_text("utf8").splitlines()
            for invalid in ("unknown", "../SKILL.md", "..\\SKILL.md", "references/plugins.md", "../../appsettings.json"):
                cli(grant, [command,*args,"--topic",invalid], 64)
        cli(grant, ["read-development-skill","--kind","review","--topic","ui-details"], 64)
        cli("", ["read-collaboration-skill","--topic","messaging"], 77)
        assert cli(grant, ["read-development-skill","--stdin"], body='{"kind":"ff-frontend-design","topic":"ui-details"}')["text"]
    print("PASS unique CLI help, legacy indexes, all collaboration topics, development topics and allowlist")


def verify(exe, case):
    project, other, state, home = [case / n for n in ("source", "destination", "state", "codex")]
    project.mkdir()
    other.mkdir()
    fixture = case / "codex-fixture.exe"
    compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework/v4.0.30319/csc.exe"
    subprocess.run([compiler, "/nologo", "/out:" + str(fixture), Path(__file__).with_name("WorkbenchEngineFixture.cs")], check=True)
    (project / "codex-window-isolation.fixture").touch()
    (project / "agent-cli-probe.fixture").touch()
    with patch.dict(os.environ, CODEX_HOME=str(home), FF_CODEX_EXE=str(fixture)), host(exe, state, project) as base:
        def cli(key, args, code=0, body=None):
            return run_cli(exe, base, key, args, code, body)

        cli("", ["list-windows"], 77)
        cli("", ["list-windows","--stdin"], 64, '{"allTopics":"yes"}')
        assert http(base,"/api/project",{"path":str(other)},"PUT")[0] == 200
        topic = http(base,"/api/topics",{"name":"Original","project":str(project)})[1]["id"]
        dest = http(base,"/api/topics",{"name":"New","project":str(other)})[1]["id"]
        route = "/api/topics/" + topic
        code, old = http(base,"/api/windows",dict(engine="codex",topic=topic,name="Worker",newSession=True))
        assert code == 200, old
        sid = old["session"]
        marker = project / ("started-"+sid+".txt")

        def launches(count):
            deadline = time.monotonic()+10
            while not marker.exists() or len(marker.read_text().splitlines()) < count:
                assert time.monotonic()<deadline, ("missing native launch",count)
                time.sleep(.1)
            assert marker.read_text().splitlines() == [sid]*count

        launches(1)
        probe=project / "agent-cli-probe.result"
        deadline=time.monotonic()+10
        while not probe.exists() or not probe.stat().st_size:
            assert time.monotonic()<deadline, "Native pane could not run the CLI by name"
            time.sleep(.1)
        assert probe.read_text().splitlines()==["0","[]"]
        history = project / "codex-history.fixture"
        history.write_text(json.dumps(dict(data=[dict(id=sid,cwd=str(project),name="Source history",updatedAt=1700000000)],nextCursor=None)))
        # Give a separate test command process the same identity as the pane, without reading any live credential.
        key = uuid4().hex + uuid4().hex
        with closing(sqlite3.connect(state/"workbench.sqlite")) as db:
            db.execute("UPDATE windows SET grant_hash=? WHERE id=?",(hashlib.sha256(key.encode()).hexdigest().upper(),old["id"]))
            db.commit()
            assert cli(key, ["list-windows","--detail","true"]) == []
            cli(key,["send-to-agent","--target","@Missing","--message","test"],66)
            cli(key,["workbench-update","--action","restart"],77)
            extension = (exe.parent/"plugins/copilot/ff-agent-cli/reader/run.mjs").as_uri()
            probe_extension = """
                const {runCommand} = await import(process.argv[1]);
                const list = JSON.parse(await runCommand({command:'list-windows'}));
                const denied = JSON.parse(await runCommand({command:'workbench-update',input:{action:'restart'}}));
                if (list.length || denied.code!==77) throw Error('Unexpected CLI authorization');
            """
            subprocess.run(["node","--input-type=module","-e",probe_extension,extension],check=True,timeout=20,
                           env=dict(os.environ,FF_P0_WINDOW_GRANT=key,FF_AGENT_PORT=str(urlsplit(base).port)))
            assert http(base,route+"/chat",{"text":"archive message"})[0] == 200
            if "--browser" in sys.argv:
                subprocess.run(["node",Path(__file__).with_suffix(".cjs"),base,topic,"finish",sid,project],check=True,timeout=60)
            else:
                assert cli(key,["finish-topic","--summary","archive test"])["released"]
            assert db.execute("SELECT closed,online,session,grant_hash,auto_start FROM windows WHERE id=?",(old["id"],)).fetchone()==(1,0,None,None,0)
            cli(key,["list-windows"],77)
        assert any(row["text"]=="archive message" for row in http(base,route+"/chat")[1])
        folder=Path(next(row["folder"] for row in http(base,"/api/topics")[1] if row["id"]==topic))
        assert folder.is_dir() and list(folder.rglob("*.md"))
        source, = http(base,"/api/released-sessions")[1]
        assert (source["windowId"],source["session"],source["project"],source["engine"],source["topic"]) == (old["id"],sid,str(project),"codex","Original")
        if "--browser" in sys.argv:
            subprocess.run(["node",Path(__file__).with_suffix(".cjs"),base,dest,old["id"],sid,project],check=True,timeout=60)
        request = dict(topic=dest, project=str(project), engine="codex", session=sid, releasedWindow=old["id"])
        for field, value in (("engine","codebuddy"),("project",str(other)),("session",str(uuid4()))):
            assert http(base,"/api/windows",dict(request,name="Wrong",**{field:value}))[0]==400
        def create(name):
            return http(base,"/api/windows",dict(request,name=name),timeout=40)
        with ThreadPoolExecutor(2) as pool:
            results = list(pool.map(create,("Resume 1","Resume 2")))
        assert sorted(code for code,_ in results)==[200,409],results
        restored=next(value for code,value in results if code==200)
        assert restored["id"]!=old["id"] and restored["session"]==sid and restored["topicId"]==dest
        launches(2)
        assert history.is_file() and http(base,"/api/windows/"+restored["id"]+"/stop",{})[0]==204
    print("PASS CLI JSON and exit codes, denied update, archived chat and grants, cross-project resume and concurrent occupancy")


if __name__=="__main__":
    with tempfile.TemporaryDirectory(prefix="ff-cli-archive-") as tmp:
        exe, case = Path(sys.argv[1]).resolve(), Path(tmp).resolve()
        verify_skill_commands(exe, case/"skills")
        if "--skills-only" not in sys.argv:
            verify(exe,case)
