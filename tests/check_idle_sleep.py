"""Exercise idle sleep with the actual workbench, a controlled clock and isolated workbench storage."""
from contextlib import closing
from pathlib import Path
from unittest.mock import patch
from uuid import uuid4
import hashlib
import json
import os
import sqlite3
import subprocess
import sys
import tempfile

from check_group_chat import agent, host, http


def build_fixture(case):
    (case / "Program.cs").write_bytes(Path(__file__).with_name("IdleSleepFixture.cs").read_bytes())
    (case / "fixture.csproj").write_text(
        '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType>'
        '<TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings>'
        '<Nullable>enable</Nullable></PropertyGroup>'
        '<ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App"/></ItemGroup></Project>', encoding="utf8")
    config = case / "NuGet.config"
    config.write_text("<configuration><packageSources><clear /></packageSources></configuration>", encoding="utf8")
    subprocess.run(["dotnet", "build", case / "fixture.csproj", "--configfile", config, "--disable-build-servers",
                    "-p:NuGetAudit=false", "-v:q"], check=True, timeout=60)
    return case / "bin/Debug/net10.0/fixture.dll"


def verify(exe, out, browser):
    out.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=out, prefix="case-") as folder:
        case = Path(folder)
        project, state = case / "project", case / "state"
        project.mkdir()
        scratch = case / "scratch"
        scratch.mkdir()
        with patch.dict(os.environ, LOCALAPPDATA=str(case / "local"), NUGET_SCRATCH=str(scratch)):
            fixture = build_fixture(case)
            settings = "/api/settings/idle-sleep"
            with host(exe, state, project, startup_timeout=40) as base, closing(sqlite3.connect(state / "workbench.sqlite")) as db:
                status, topic = http(base, "/api/topics", dict(name="自动休眠隔离验证", project=str(project)))
                assert status == 200, topic
                topic = topic["id"]
                view = {"X-FF-View": http(base, "/api/page", {}, **{"X-FF-Page": "open"})[1]}
                status, linked = http(base, "/api/topics", dict(name="获准跨组派单", project=str(project)))
                assert status == 200, linked
                peer_topic = linked["id"]
                assert http(base, f"/api/topics/{peer_topic}/chat/links", {"group": topic}, **view)[0] == 204
                assert http(base, settings)[0] == 403
                assert http(base, settings, {"idleSleepMinutes": 0}, "PUT")[0] == 403
                assert http(base, settings, **view) == (200, {"idleSleepMinutes": 20})
                assert db.execute("SELECT count(*) FROM settings WHERE key='idle_sleep_minutes'").fetchone() == (0,)
                for payload in [{}, *({"idleSleepMinutes": minutes} for minutes in [-1, 1, 4, 5.5, 1441, None])]:
                    assert http(base, settings, payload, "PUT", **view)[0] == 400, payload
                for minutes in (5, 1440, 0):
                    assert http(base, settings, {"idleSleepMinutes": minutes}, "PUT", **view) == (200, {"idleSleepMinutes": minutes})

            if browser:
                with closing(sqlite3.connect(state / "workbench.sqlite")) as db:
                    db.execute("ALTER TABLE windows DROP COLUMN idle_sleeping")
                    db.commit()
                with host(exe, state, project, startup_timeout=40) as base:
                    subprocess.run(["node", Path(__file__).with_suffix(".cjs"), base, out], check=True, timeout=75)

            with closing(sqlite3.connect(state / "workbench.sqlite")) as db:
                def create_agent(name):
                    window, grant = agent(db, topic, project, name)
                    session = str(uuid4())
                    db.execute("UPDATE windows SET session=?,auto_receive=1 WHERE id=?", (session, window))
                    return [window, hashlib.sha256(grant.encode()).hexdigest().upper(), session]

                def run(scenario, members, schedules=()):
                    db.commit()
                    subprocess.run(["dotnet", fixture, exe, state, topic, scenario,
                                    json.dumps(members), json.dumps(schedules), peer_topic], check=True, timeout=25)

                db.execute("INSERT OR REPLACE INTO settings VALUES('idle_sleep_minutes','0')")
                run("disabled", {"quiet": create_agent("禁用保留")})
                db.execute("DELETE FROM settings WHERE key='idle_sleep_minutes'")

                names = ("quiet", "working", "pending", "writing", "confirmation", "approval", "nativeApproval", "draft", "active",
                         "plugin", "output", "keyboard", "generation", "continuation", "transcript")
                members = {name: create_agent(name) for name in names}
                peer_leader, _ = agent(db, peer_topic, project, "合作组组长")
                for group, leader in [(topic, members["quiet"][0]), (peer_topic, peer_leader)]:
                    db.execute("UPDATE topics SET leader_window_id=? WHERE id=?", (leader, group))
                for name, state_value, work in (("working", "delivered", "working"), ("pending", "pending", "queued"),
                                                ("writing", "writing", "queued")):
                    db.execute("""INSERT INTO inbox(id,source,target,sender,text,files,document,state,topic_id,created_at,work_state)
                                  VALUES(?,?,?,?,?,'[]',0,?,?,CURRENT_TIMESTAMP,?)""",
                               (uuid4().hex, "user", members[name][0], "验证", "保留原任务", state_value, topic, work))
                db.execute("INSERT INTO user_confirmations VALUES(?,?,?,?,?,?,'pending',NULL)",
                           (uuid4().hex, topic, members["confirmation"][0], "验证", str(project), "{}"))
                db.execute("""INSERT INTO session_continuation(id,window_id,engine,old_session,title,summary)
                              VALUES(?,?,'codex',?,'续接','保留')""",
                           (uuid4().hex, members["continuation"][0], members["continuation"][2]))
                schedules = [uuid4().hex, uuid4().hex]
                rule = json.dumps({"Kind": "interval", "IntervalSeconds": 60})
                for schedule in schedules:
                    db.execute("""INSERT INTO scheduled_tasks(id,topic,target,name,message,rule,status,next_run_utc)
                                  VALUES(?,?,?,'定时唤醒','隔离任务',?,'enabled',CAST(strftime('%s','now') AS INTEGER))""",
                               (schedule, topic, members["quiet"][0], rule))
                run("default", members, schedules)
                assert db.execute("SELECT count(*) FROM agent_interrupt").fetchone() == (0,)
                assert db.execute("SELECT count(*) FROM chat_post").fetchone() == (3,), "only the three explicit sends belong in chat"
                assert db.execute("SELECT state,work_state FROM inbox WHERE target=?", (members["working"][0],)).fetchone() == ("delivered", "working")
    print("PASS settings permissions and boundaries, sleep blockers, graceful stop and same-session wake claim")


if __name__ == "__main__":
    verify(Path(sys.argv[1]).resolve(), Path(sys.argv[2]).resolve(), "--browser" in sys.argv[3:])
