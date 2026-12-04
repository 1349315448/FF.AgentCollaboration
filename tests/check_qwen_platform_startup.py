"""Exercise a real Qwen Code ACP CLI with an isolated profile and loopback model."""
from contextlib import closing
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from unittest.mock import patch
from uuid import uuid4
import hashlib
import json
import os
import re
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time

from check_platform_terminal import send_keys
from check_workbench import host, http


class Model(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_POST(self):
        assert self.path == "/v1/chat/completions", self.path
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        tool_names = {tool.get("function", {}).get("name", "") for tool in request.get("tools", [])}
        self.server.tool_names.update(tool_names)
        if any("ff_collab" in name for name in tool_names):
            self.server.bridge_seen = True
        chunks = [
            {"delta": {"role": "assistant", "content": "QWEN_STARTUP_HISTORY"}, "finish_reason": None},
            {"delta": {}, "finish_reason": "stop"},
        ]
        body = "".join(
            "data: " + json.dumps({"id": "local-qwen", "object": "chat.completion.chunk",
                                    "choices": [{"index": 0, **chunk}]}) + "\n\n"
            for chunk in chunks
        ) + "data: [DONE]\n\n"
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Content-Length", str(len(body.encode())))
        self.end_headers()
        self.wfile.write(body.encode())


def wait_until(check, describe, timeout=45):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if result := check():
            return result
        time.sleep(.1)
    raise AssertionError(describe)


def verify(exe, qwen_entry, case, stdio=False):
    project = case / "project"
    project.mkdir()
    root = case / "state"
    profile = case / "qwen-home"
    profile.mkdir()
    runtime = case / "qwen-runtime"
    spelling = str(project).lower() if os.name == "nt" else str(project)
    history = runtime / "projects" / re.sub(r"[^a-zA-Z0-9]", "-", spelling)
    chats = history / "chats"
    chats.mkdir(parents=True)
    archived = history / "archived"
    archived.mkdir()
    node = shutil.which("node")
    assert node, "Node.js is required"
    launcher = qwen_entry
    if os.name != "nt":
        import shlex
        launcher = case / "qwen"
        launcher.write_text(f"#!/bin/sh\nexec {shlex.quote(node)} {shlex.quote(str(qwen_entry))} \"$@\"\n")
        launcher.chmod(0o700)

    with ThreadingHTTPServer(("127.0.0.1", 0), Model) as mock:
        mock.bridge_seen = False
        mock.tool_names = set()
        server = threading.Thread(target=mock.serve_forever, daemon=True)
        server.start()
        endpoint = f"http://127.0.0.1:{mock.server_port}/v1"
        def provider(id, name):
            return dict(id=id, name=name, baseUrl=endpoint, envKey="OPENAI_API_KEY")

        (profile / "settings.json").write_text(json.dumps({
            "security": {"auth": {"selectedType": "openai"}, "workspaceTrust": {"enabled": False}},
            "tools": {"toolSearch": {"enabled": False}},
            "modelProviders": {"openai": [provider("local-model", "Local default"),
                                          provider("qwen3.5-plus", "Legacy plan model")]},
        }))
        env = dict(FF_QWEN_EXE=str(launcher), QWEN_HOME=str(profile), QWEN_RUNTIME_DIR=str(runtime),
                   QWEN_CODE_SYSTEM_SETTINGS_PATH=str(case / "system.json"),
                   QWEN_CODE_SYSTEM_DEFAULTS_PATH=str(case / "defaults.json"),
                   OPENAI_BASE_URL=endpoint, OPENAI_MODEL="local-model", OPENAI_API_KEY="loopback-test",
                   HOME=str(case), NO_COLOR="1")
        try:
            with patch.dict(os.environ, env), host(exe, root, project) as base, closing(sqlite3.connect(root / "workbench.sqlite")) as db:
                def api(route, body=None, method=None):
                    status, result = http(base, "/api/" + route, body, method, timeout=40)
                    assert status < 300, (route, status, result)
                    return result

                topic = api("topics", {"name": "Qwen startup", "project": str(project)})["id"]

                def add(name, session=None, model=None, mode="platform"):
                    wid = uuid4().hex
                    db.execute("""INSERT INTO windows(id,name,engine,project,topic_id,session,session_title,model,terminal_mode)
                                  VALUES(?,?,'qwen',?,?,?,'Qwen startup',?,?)""",
                               (wid, name, str(project), topic, session, model, mode))
                    db.commit()
                    return wid

                def view(wid):
                    return next(window for window in api("state")["windows"] if window["agent"]["id"] == wid)

                def open_platform(wid):
                    api(f"windows/{wid}/start", {})
                    def started():
                        state = view(wid)
                        assert not state.get("wakeError"), state.get("wakeError")
                        return state if state["activity"] == "idle" else None
                    try:
                        state = wait_until(started, "Qwen did not reach idle")
                    except AssertionError:
                        current = view(wid)
                        if current["agent"]["online"]:
                            replay = send_keys(base, f"windows/{wid}", (), dwell=1)
                            print(replay[-1800:].decode("utf-8", errors="replace").encode("ascii", errors="backslashreplace").decode())
                        raise
                    assert state["effectiveTerminalMode"] == "platform", state
                    return state["agent"]

                def stop(wid):
                    api(f"windows/{wid}/stop", {})

                if stdio:
                    # Run the real pane and its MCP bridge without depending on Windows ConPTY.
                    # The grant and all session rows belong to this disposable SQLite database.
                    workbench = ["dotnet", str(exe)] if exe.suffix == ".dll" else [str(exe)]
                    def run(wid, commands="/exit\n"):
                        grant = uuid4().hex + uuid4().hex
                        hashed = hashlib.sha256(grant.encode()).hexdigest().upper()
                        db.execute("UPDATE windows SET online=1,active_terminal_mode='platform',grant_hash=? WHERE id=?", (hashed, wid))
                        db.commit()
                        agent = view(wid)["agent"]
                        bridge = dict(name="ff_collab", command=shutil.which(workbench[0]),
                                      args=[*workbench[1:], "workbench-mcp", str(root)], env=[])
                        return subprocess.run(
                            [*workbench, "platform-terminal", "qwen", agent.get("session") or "-"],
                            cwd=project, input=commands, text=True, encoding="utf-8", capture_output=True, timeout=65,
                            env=dict(os.environ, FF_AGENT_PORT=base.rsplit(":",1)[-1], FF_P0_WINDOW_GRANT=grant,
                                     FF_DSH_WORKBENCH_ROOT=str(root), FF_DSH_MCP_SERVERS=json.dumps([bridge]),
                                     FF_DSH_MODEL=agent.get("model") or "", FF_DSH_EFFORT="", FF_PLATFORM_ACP_MODE=""),
                        )

                    def check(wid, commands="/exit\n"):
                        result = run(wid, commands)
                        assert result.returncode == 0, (result.stdout[-1200:], result.stderr)
                        return result.stdout

                    wid = add("fresh")
                    assert "QWEN_STARTUP_HISTORY" in check(wid, "Exercise saved Qwen history.\nVerify ready tools.\n/exit\n")
                    assert mock.bridge_seen, sorted(mock.tool_names)
                    sid = view(wid)["agent"]["session"]
                    assert (chats / f"{sid}.jsonl").stat().st_size > 0
                    assert "QWEN_STARTUP_HISTORY" in check(wid) and view(wid)["agent"]["session"] == sid
                    print("PASS real Qwen ACP startup with ff_collab and persisted conversation replay")

                    for model in ("qwen3.5-plus", "qwen3.5-plus(openai)", "obsolete-model"):
                        sid = str(uuid4())
                        (chats / f"{sid}.jsonl").touch()
                        wid = add(model, sid, model)
                        check(wid)
                        recovered = view(wid)["agent"]
                        expected = "local-model(openai)" if model == "obsolete-model" else "qwen3.5-plus(openai)"
                        assert recovered["session"] != sid and recovered["model"] == expected, recovered
                    print("PASS real Qwen zero-byte recovery with both legacy spellings and unavailable model")

                    for proof in ("unused", "unknown", "archived"):
                        sid = str(uuid4())
                        wid = add(proof, sid)
                        if proof != "unknown":
                            db.execute("INSERT INTO settings(key,value) VALUES(?,?)", ("qwen_unused."+wid,sid))
                            db.commit()
                        if proof == "archived":
                            (archived / f"{sid}.jsonl").write_text("previous history")
                        result = run(wid)
                        if proof == "unused":
                            assert result.returncode == 0 and view(wid)["agent"]["session"] != sid, result.stderr
                        else:
                            assert result.returncode == 1 and "-32002" in result.stderr, result.stderr
                            assert view(wid)["agent"]["session"] == sid
                    print("PASS real Qwen missing session with recorded provenance; unknown and archived IDs retained")
                    return

                wid = add("fresh")
                sid = open_platform(wid)["session"]
                api(f"topics/{topic}/chat", {"text": "Exercise saved Qwen history.", "targets": [wid]})
                transcript_route = f"windows/{wid}/platform-transcript"
                def complete():
                    return any("QWEN_STARTUP_HISTORY" in (item.get("answer") or "") and not item.get("inProgress")
                               for item in api(transcript_route)["entries"])
                wait_until(complete, "Qwen did not complete a real ACP turn on the mock model")
                assert mock.bridge_seen, sorted(mock.tool_names)
                assert (chats / f"{sid}.jsonl").stat().st_size > 0
                stop(wid)
                assert open_platform(wid)["session"] == sid
                wait_until(complete, "Qwen history did not replay after restarting")
                stop(wid)
                print("PASS real Qwen platform startup, first turn and historical restart")

                for model in ("qwen3.5-plus", "qwen3.5-plus(openai)", "obsolete-model"):
                    empty = str(uuid4())
                    (chats / f"{empty}.jsonl").touch()
                    wid = add(model, empty, model)
                    recovered = open_platform(wid)
                    expected = "local-model(openai)" if model == "obsolete-model" else "qwen3.5-plus(openai)"
                    assert recovered["session"] != empty and recovered["model"] == expected, recovered
                    stop(wid)
                print("PASS real Qwen empty-file recovery with both legacy model spellings and unavailable model")

                wid = add("native preallocation", mode="native")
                api(f"windows/{wid}/start", {})
                sid = view(wid)["agent"]["session"]
                assert sid and not (chats / f"{sid}.jsonl").exists(), sid
                stop(wid)
                api(f"windows/{wid}/config", {"terminalMode": "platform"}, "PUT")
                assert open_platform(wid)["session"] != sid
                stop(wid)
                print("PASS real native preallocation, safe replacement in platform mode")

                for archived_session in (False, True):
                    sid = str(uuid4())
                    if archived_session:
                        (archived / f"{sid}.jsonl").write_text("previous history")
                    wid = add("unknown or archived", sid)
                    api(f"windows/{wid}/start", {})
                    failure = wait_until(lambda: view(wid).get("wakeError"), "startup failure missing from API")
                    assert "-32002" in failure and view(wid)["agent"]["session"] == sid, failure
                print("PASS missing unproven and archived bindings kept, wakeError includes -32002")
        finally:
            mock.shutdown()


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="ff-qwen-startup-") as case:
        verify(Path(sys.argv[1]).resolve(), Path(sys.argv[2]).resolve(), Path(case).resolve(), "--stdio" in sys.argv[3:])
