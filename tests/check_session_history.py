"""Exercise archive/restore and permanent deletion against installed CLIs using disposable, model-free history."""
from contextlib import closing
from datetime import datetime, timezone
from functools import partial
import json
import msvcrt
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import time
from unittest.mock import patch
from urllib.parse import urlencode
from uuid import uuid4

from check_workbench import host, http as workbench_http

# History requests can start several native CLI processes and probe their live sessions.
http = partial(workbench_http, timeout=60)


def seed(engine, home, project):
    sid = str(uuid4())
    now = datetime.now(timezone.utc)
    timestamp = now.isoformat(timespec="milliseconds").replace("+00:00", "Z")
    if engine == "codex":
        folder = home / "sessions" / now.strftime("%Y/%m/%d")
        folder.mkdir(parents=True, exist_ok=True)
        path = folder / f"rollout-{now:%Y-%m-%dT%H-%M-%S}-{sid}.jsonl"
        meta = dict(id=sid, cwd=str(project), timestamp=timestamp, originator="codex_cli_rs",
                    cli_version="0.160.0", source="cli", model_provider="openai")
        records = [dict(timestamp=timestamp, type="session_meta", payload=meta),
                   dict(timestamp=timestamp, type="event_msg", payload=dict(type="user_message", message="Drawer test"))]
    else:
        folder = home / "session-state" / sid
        folder.mkdir(parents=True)
        path = folder / "events.jsonl"
        (folder / "workspace.yaml").write_text(f"id: {sid}\ncwd: {project}\nsummary: Drawer test\n", encoding="utf8")
        first = str(uuid4())
        records = [dict(type="session.start", id=first, timestamp=timestamp, parentId=None,
                        data=dict(sessionId=sid, startTime=timestamp, version=1, producer="copilot-agent",
                                  context=dict(cwd=str(project)))),
                   dict(type="user.message", id=str(uuid4()), timestamp=timestamp, parentId=first,
                        data=dict(content="Drawer test", attachments=[]))]
    path.write_text("".join(json.dumps(record) + "\n" for record in records), encoding="utf8")
    return sid, path


def verify_codex_window_isolation(executable, case):
    project, home, state = (case / name for name in ("project", "codex", "workbench"))
    project.mkdir(parents=True)
    fixture = case / "codex-fixture.exe"
    compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework/v4.0.30319/csc.exe"
    subprocess.run([compiler, "/nologo", "/out:" + str(fixture),
                    Path(__file__).with_name("WorkbenchEngineFixture.cs")], check=True)
    (project / "codex-window-isolation.fixture").touch()

    def console_hosts():
        # Query the running image. A misplaced DLL can silently launch the system console.
        paths = subprocess.check_output(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
            "[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false); "
            "Get-Process -Name OpenConsole -ErrorAction SilentlyContinue | ForEach-Object {"
            "if ($_.Path) {Write-Output ($_.Id.ToString() + '|' + $_.Path)}}; exit 0"],
            encoding="utf8")
        result = set()
        for line in paths.splitlines():
            pid, path = line.split("|", 1)
            if Path(path).is_relative_to(Path(executable).resolve().parent):
                assert (Path(path).parent / "conpty.dll").is_file(), path
                result.add(int(pid))
        return result

    def wait_for_launch(session, count=1):
        marker = project / f"started-{session}.txt"
        deadline = time.monotonic() + 8
        while not marker.exists() or len(marker.read_text().splitlines()) < count:
            assert time.monotonic() < deadline, "Codex fixture did not start the saved session"
            time.sleep(.1)

    with patch.dict(os.environ, CODEX_HOME=str(home), FF_CODEX_EXE=str(fixture)), host(executable, state, project) as base:
        topic = http(base, "/api/topics", {"name":"Independent sessions", "project":str(project)})[1]["id"]
        windows = []
        pane_hosts = []
        for name in ("First", "Second"):
            before = console_hosts()
            status, window = http(base, "/api/windows", {"engine":"codex", "topic":topic, "name":name, "newSession":True})
            assert status == 200, (status, window)
            windows.append(window)
            wait_for_launch(window["session"])
            launched = console_hosts() - before
            assert len(launched) == 1, f"Expected one bundled OpenConsole for {name}, found {launched}"
            pane_hosts.append(launched.pop())
        first, second = windows
        assert first["session"] != second["session"]
        route = "/api/windows/" + second["id"]
        assert http(base, route + "/stop", {})[0] == 204
        live = console_hosts()
        assert pane_hosts[0] in live and pane_hosts[1] not in live, (pane_hosts, live)
        existing_lock = home / "thread-writer-locks" / (second["session"] + ".lock")
        with existing_lock.open("rb+") as lock:
            msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
            assert http(base, route + "/start", {})[0] == 409
        assert http(base, route + "/start", {})[0] == 204
        wait_for_launch(second["session"], 2)
        bindings = {w["agent"]["id"]:w["agent"] for w in http(base, "/api/state")[1]["windows"]}
        assert all(bindings[w["id"]]["online"] and bindings[w["id"]]["session"] == w["session"] for w in windows)
        assert (project / f"started-{first['session']}.txt").read_text().splitlines() == [first["session"]]
    print("PASS two Codex panes preserve independent sessions and reject a separately held native writer")


def verify_copilot_terminal_binding(executable, case):
    project, other, home, state = (case / name for name in ("project", "other", "copilot", "workbench"))
    project.mkdir(parents=True)
    other.mkdir()
    old, old_file = seed("copilot", home, project)
    selected, selected_file = seed("copilot", home, project)
    foreign, foreign_file = seed("copilot", home, other)
    fixture = case / "copilot-fixture.exe"
    compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework/v4.0.30319/csc.exe"
    subprocess.run([compiler, "/nologo", "/out:" + str(fixture),
                    Path(__file__).with_name("WorkbenchEngineFixture.cs")], check=True)
    control = project / "copilot-switch.fixture"
    control.write_text("")
    # A marker for a live process outside the pane must never change the binding.
    outside_marker = selected_file.parent / f"inuse.{os.getpid()}.lock"
    outside_marker.touch()
    window = uuid4().hex
    route = f"/api/windows/{window}"

    def wait_for(probe):
        deadline = time.monotonic() + 9
        while not probe():
            assert time.monotonic() < deadline, "Copilot fixture did not reach the expected session"
            time.sleep(.1)

    with patch.dict(os.environ, COPILOT_HOME=str(home), FF_COPILOT_EXE=str(fixture)):
        with host(executable, state, project) as base:
            topic = http(base, "/api/topics", {"name":"Native switch", "project":str(project)})[1]["id"]
            with closing(sqlite3.connect(state / "workbench.sqlite")) as db:
                db.execute("INSERT INTO windows(id,name,engine,project,topic_id,session,session_title) VALUES(?,?,?,?,?,?,?)",
                           (window, "Copilot", "copilot", str(project), topic, old, "Original"))
                db.commit()

            def binding():
                return next(w["agent"] for w in http(base, "/api/state")[1]["windows"] if w["agent"]["id"] == window)

            assert http(base, route + "/start", {})[0] == 204
            wait_for(lambda: list(old_file.parent.glob("inuse.*.hold")))
            assert binding()["session"] == old
            outside_marker.unlink()
            control.write_text(foreign)
            wait_for(lambda: list(foreign_file.parent.glob("inuse.*.hold")))
            time.sleep(2.2)
            assert binding()["session"] == old
            control.write_text(selected)
            wait_for(lambda: list(selected_file.parent.glob("inuse.*.hold")))
            assert http(base, route + "/stop", {})[0] == 204
            updated = binding()
            assert updated["session"] == selected and updated["sessionTitle"] == "Drawer test", updated
            control.write_text("")
        with host(executable, state, project) as base:
            restarted = http(base, route + "/start", {})
            assert restarted[0] == 204, restarted
            assert binding()["session"] == selected
            assert http(base, route + "/stop", {})[0] == 204
    print("PASS Copilot pane ownership, same-project resume, immediate stop and persisted session after host restart")


def verify(executable, case):
    state = case / "workbench"
    project, other = case / "one", case / "two"
    project.mkdir()
    other.mkdir()
    env = {key: str(case / key) for key in ("CODEX_HOME", "COPILOT_HOME")}
    holdings = {}
    with patch.dict(os.environ, env):
        with host(executable, state, project) as base:
            topic = http(base, "/api/topics", {"name": "Drawer", "project": str(project)})[1]["id"]
            for engine, key in (("codex", "CODEX_HOME"), ("copilot", "COPILOT_HOME")):
                home = Path(env[key])
                sid, path = seed(engine, home, project)
                foreign, foreign_path = seed(engine, home, other)
                window, bound = uuid4().hex, uuid4().hex
                with closing(sqlite3.connect(state / "workbench.sqlite")) as db:
                    for id_, session in ((window, None), (bound, sid)):
                        db.execute("INSERT INTO windows(id,name,engine,project,topic_id,session) VALUES(?,?,?,?,?,?)",
                                   (id_, id_, engine, str(project), topic, session))
                    db.commit()
                route = f"/api/windows/{window}/history/"
                normal = f"/api/sessions/{engine}?" + urlencode({"project": str(project)})
                archive = normal + "&archived=true"
                assert http(base, normal)[1] == []
                all_rows = http(base, normal + "&includeBound=true")[1]
                assert any(s["id"] == sid and s["mayBeInUse"] for s in all_rows), (engine, all_rows)
                assert http(base, route + "delete", {"session": sid})[0] == 409
                assert http(base, route + "delete", {"session": foreign})[0] == 409
                assert path.exists() and foreign_path.exists()
                assert http(base, "/api/windows/" + bound, method="DELETE")[0] == 204
                if engine == "codex":
                    writer_lock = home / "thread-writer-locks" / (sid + ".lock")
                    writer_lock.parent.mkdir(exist_ok=True)
                    with writer_lock.open("ab+") as lock:
                        msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
                        assert http(base, route + "delete", {"session": sid})[0] == 409
                else:
                    writer_lock = path.parent / f"inuse.{os.getpid()}.lock"
                    writer_lock.write_text(str(os.getpid()))
                    assert http(base, route + "delete", {"session": sid})[0] == 409
                    writer_lock.unlink()
                assert path.exists()
                assert http(base, route + "archive", {"session": sid})[0] == 204
                assert http(base, normal)[1] == [] and http(base, archive)[1][0]["id"] == sid
                holdings[engine] = (sid, path, foreign_path, route, normal, archive, home)
        with host(executable, state, project) as base:
            for engine, (sid, path, foreign_path, route, normal, archive, home) in holdings.items():
                assert http(base, archive)[1][0]["id"] == sid
                assert http(base, route + "restore", {"session": sid, "archived": True})[0] == 204
                assert http(base, normal)[1][0]["id"] == sid
                assert http(base, route + "delete", {"session": sid, "archived": True})[0] == 409
                assert http(base, route + "delete", {"session": sid})[0] == 204
                assert not path.exists() and foreign_path.exists()
                archived_id, archived_path = seed(engine, home, project)
                assert http(base, route + "archive", {"session": archived_id})[0] == 204
                assert http(base, route + "delete", {"session": archived_id, "archived": True})[0] == 204
                assert http(base, normal)[1] == [] and http(base, archive)[1] == []
                assert not archived_path.exists() and foreign_path.exists()
                if engine == "codex":
                    assert not list(home.rglob(f"*{archived_id}*.jsonl"))
                print(f"PASS {engine}: bound and foreign protection, archive across restart, restore, native delete from both lists")
            engines = http(base, "/api/engines?detail=true")[1]
            return next(item["path"] for item in engines if item["engine"] == "copilot")


def verify_titles(executable, case, native_copilot):
    project = case / "project"
    project.mkdir(parents=True)
    env = {key: str(case / key) for key in ("CODEX_HOME", "COPILOT_HOME")}
    codex_home = Path(env["CODEX_HOME"])
    codex_home.mkdir()
    (codex_home / "auth.json").write_text(json.dumps({"OPENAI_API_KEY": "local-history-test"}), encoding="utf8")
    env["OPENAI_BASE_URL"] = "http://127.0.0.1:1/v1"
    # A disposable Copilot account answers the headless auth probe. The installed
    # CLI still owns every terminal, history file, fork and title in this test.
    assert native_copilot and Path(native_copilot).is_file(), "Copilot CLI is required"
    compiler = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework/v4.0.30319/csc.exe"
    account_fixture = case / "account-fixture.exe"
    subprocess.run([compiler, "/nologo", "/out:" + str(account_fixture),
                    Path(__file__).with_name("WorkbenchEngineFixture.cs")], check=True)
    copilot = case / "copilot-history.cmd"
    copilot.write_text('@echo off\nif "%~1"=="--headless" goto account\n'
                       '"%FF_TEST_NATIVE_COPILOT%" %*\nexit /b %errorlevel%\n'
                       ':account\n"%~dp0account-fixture.exe" %*\n', encoding="ascii")
    env.update(FF_COPILOT_EXE=str(copilot), FF_TEST_NATIVE_COPILOT=native_copilot)
    with patch.dict(os.environ, env), host(executable, case / "state", project) as base:
        for engine, key in (("codex", "CODEX_HOME"), ("copilot", "COPILOT_HOME")):
            home = Path(env[key])
            original, source_file = seed(engine, home, project)
            topic_name = "中文话题 " + engine
            topic = http(base, "/api/topics", {"name": topic_name, "project": str(project)})[1]["id"]
            agent_name = "接口 开发"
            window = {"name": agent_name, "topic": topic, "engine": engine}
            catalog = "/api/sessions/" + engine + "?" + urlencode({"project": str(project), "includeBound": "true"})

            def titles():
                status, sessions = http(base, catalog)
                assert status == 200 and isinstance(sessions, list), (engine, status, sessions)
                return {row["id"]: row["name"] for row in sessions}

            def check_native_title(sid, expected):
                if engine == "codex":
                    # 原生 /resume 名称索引，空会话尚未出现在 thread/list 中。
                    names = [json.loads(line) for line in (home / "session_index.jsonl").read_text(encoding="utf8").splitlines()]
                    assert [row["thread_name"] for row in names if row["id"] == sid][-1] == expected
                else:
                    deadline = time.monotonic() + 20
                    while titles().get(sid) != expected:
                        assert time.monotonic() < deadline, (sid, expected)
                        time.sleep(.2)
                    assert "user_named: true" in (home / "session-state" / sid / "workspace.yaml").read_text(encoding="utf8")

            before = titles()[original]
            # Codex 选择已有会话，Copilot 自动接续唯一的最近会话。
            selection = {"session": original} if engine == "codex" else {"newSession": False}
            status, resumed = http(base, "/api/windows", {**window, **selection})
            assert status == 200 and resumed["session"] == original and titles()[original] == before
            assert resumed["sessionTitle"] == before, (engine, resumed["sessionTitle"], before)
            assert http(base, "/api/windows/" + resumed["id"], method="DELETE")[0] == 204
            status, forked = http(base, "/api/windows", {**window,"session":original,"forkSession":True})
            assert status == 200 and forked["session"] != original, (engine,status,forked)
            assert forked["sessionTitle"] == topic_name + "-" + agent_name
            branch = forked["session"]
            check_native_title(branch, topic_name + "-" + agent_name)
            branch_file = (next(home.rglob("*" + branch + "*.jsonl")) if engine == "codex"
                           else home / "session-state" / branch / "events.jsonl")
            assert "Drawer test" in branch_file.read_text("utf8") and "Drawer test" in source_file.read_text("utf8")
            assert titles()[original] == before
            assert http(base, "/api/windows/" + forked["id"], method="DELETE")[0] == 204
            print(f"PASS {engine}: native fork has independent ID, original context and independent title")
            status, fresh = http(base, "/api/windows", {**window, "newSession": True})
            assert status == 200 and fresh["session"] != original
            check_native_title(fresh["session"], topic_name + "-" + agent_name)
            route = "/api/windows/" + fresh["id"]

            def bound_session():
                windows = http(base, "/api/state")[1]["windows"]
                return next(row["agent"]["session"] for row in windows if row["agent"]["id"] == fresh["id"])

            assert http(base, route + "/session", {"newSession": True})[0] == 204
            second = bound_session()
            assert second not in (original, fresh["session"])
            check_native_title(second, topic_name + "-" + agent_name)
            assert http(base, route + "/session", {"session": original})[0] == 204
            assert titles()[original] == before
            topic_name += " 二期"
            assert http(base, "/api/topics/" + topic, {"name": topic_name, "project": str(project)}, "PUT")[0] == 200
            assert http(base, route + "/session", {"newSession": True})[0] == 204
            current = bound_session()
            assert current not in (original, fresh["session"], second)
            check_native_title(current, topic_name + "-" + agent_name)
            assert titles()[original] == before
            assert http(base, route, method="DELETE")[0] == 204
            print(f"PASS {engine}: native topic-agent title at creation and after switching, original title preserved")


if __name__ == "__main__":
    temp = Path(tempfile.gettempdir()) / "codex-task"
    temp.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=temp, prefix="ff-session-history-") as work:
        executable = Path(sys.argv[1]).resolve()
        case = Path(work).resolve()
        verify_codex_window_isolation(executable, case / "codex-isolation")
        verify_copilot_terminal_binding(executable, case / "copilot-switch")
        native_copilot = verify(executable, case)
        verify_titles(executable, case / "titles", native_copilot)
