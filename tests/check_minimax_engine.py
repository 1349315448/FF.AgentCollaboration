"""Run MiniMax Code with a disposable profile and a loopback model provider."""
from contextlib import closing
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import urlencode, urlsplit
from unittest.mock import patch
import json
import os
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time

from check_group_chat import agent, host, http


class ModelProvider(BaseHTTPRequestHandler):
    def do_POST(self):
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        if self.path.endswith("/input_tokens"):
            return self.reply("application/json", '{"object":"response.input_tokens","input_tokens":12}')
        self.server.requests.append(request)
        model = request["model"]
        base = {"id": "fixture", "created": 0, "model": model}
        usage = {"prompt_tokens": 12, "completion_tokens": 4, "total_tokens": 16}
        text = "isolated MiniMax reply"
        if request.get("stream"):
            delta, reason = {"role": "assistant", "content": text}, "stop"
            messages = request["messages"]
            tools = {tool["function"]["name"] for tool in request.get("tools", []) if tool.get("function")}
            search, collab = "tool_search", "mcp__ff_collab__collab_call"
            current = any(msg["role"] == "user" and "hello via workbench" in str(msg["content"]) for msg in messages)
            previous = {tool["function"]["name"] for msg in messages for tool in (msg.get("tool_calls") or [])}
            call = None
            if current and collab in tools and collab not in previous:
                call = (collab, {"command": "list_windows", "args": {"detail": True}})
            elif current and search in tools and search not in previous and collab not in previous:
                call = (search, {"query": "mcp__ff_collab"})
            if call:
                name, args = call
                delta = {"role": "assistant", "tool_calls": [{"index": 0, "id": f"call_{name}",
                    "type": "function", "function": {"name": name, "arguments": json.dumps(args)}}]}
                reason = "tool_calls"
            frames = [
                {"choices": [{"index": 0, "delta": delta, "finish_reason": None}]},
                {"choices": [{"index": 0, "delta": {}, "finish_reason": reason}], "usage": usage},
            ]
            data = "".join("data: " + json.dumps(dict(base, object="chat.completion.chunk", **frame)) + "\n\n"
                           for frame in frames) + "data: [DONE]\n\n"
            self.reply("text/event-stream", data)
        else:
            self.reply("application/json", json.dumps(dict(base, object="chat.completion", usage=usage,
                choices=[{"index": 0, "message": {"role": "assistant", "content": text}, "finish_reason": "stop"}])))

    def reply(self, content_type, data):
        payload = data.encode()
        self.send_response(200)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)

    def log_message(self, *args):
        pass


def until(test, timeout=35):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if result := test():
            return result
        time.sleep(.1)
    raise AssertionError("MiniMax fixture timed out")


def verify(candidate, cli, root):
    profile, project, state = (root / folder for folder in ("profile", "project", "state"))
    project.mkdir()
    profile.mkdir()
    node = shutil.which("node")
    dotnet = shutil.which("dotnet")
    launcher = root / ("mcode.cmd" if os.name == "nt" else "mcode")
    if os.name == "nt":
        launcher.write_text(f'@echo off\n"{node}" "{cli}" %*\n', encoding="utf8")
    else:
        launcher.write_text(f'#!/bin/sh\nexec "{node}" "{cli}" "$@"\n', encoding="utf8")
        launcher.chmod(0o700)

    with ThreadingHTTPServer(("127.0.0.1", 0), ModelProvider) as provider:
        provider.requests = []
        threading.Thread(target=provider.serve_forever, daemon=True).start()
        overrides = {"FF_MINIMAX_EXE": str(launcher), "MINIMAX_DATA_DIR": str(profile),
                     "FF_MCODE_FIXTURE_KEY": "isolated-fixture", "FF_HTTPS_PROXY": ""}
        try:
            with patch.dict(os.environ, overrides), host(candidate, state, project, startup_timeout=40) as base:
                qs = "?" + urlencode({"project": str(project)})

                def api(route, body=None, method=None, **headers):
                    status, result = http(base, "/api/" + route, body, method, timeout=65, **headers)
                    assert status < 300, (route, status, result)
                    return result

                capabilities = api("engines/capabilities")["minimax"]
                assert capabilities["defaultTerminalMode"] == "platform" and not capabilities["supportsNativeTerminal"]
                assert api("engines/minimax/installed")["ready"]
                assert api("engines/minimax/account" + qs)["status"] == "signed-out"
                subprocess.run([node, cli, "provider", "add", "--name", "FF ACP Fixture",
                                "--base-url", f"http://127.0.0.1:{provider.server_port}/v1",
                                "--api-format", "openai-completions", "--model", "fixture-model", "--model", "fixture-alt",
                                "--context-limit", "16000", "--output-limit", "1024",
                                "--api-key-env", "FF_MCODE_FIXTURE_KEY", "--use"],
                               cwd=project, check=True, timeout=30)
                assert api("engines/minimax/account" + qs)["status"] == "configured"
                models = api("models/minimax" + qs)
                ids = {model["id"] for model in models}
                alt = "custom_provider:ff-acp-fixture/fixture-alt"
                assert alt in ids and any("#thinking" in model_id for model_id in ids), models
                assert api("quota/minimax" + qs)["status"] == "unsupported"

                topic = api("topics", {"project": str(project), "name": "MiniMax 隔离验证"})["id"]
                other_topic = api("topics", {"project": str(project), "name": "未授权小组"})["id"]
                with closing(sqlite3.connect(state / "workbench.sqlite")) as db:
                    window, grant = agent(db, topic, project, "MiniMax fixture")
                    peer, _ = agent(db, topic, project, "Visible peer")
                    outside, _ = agent(db, other_topic, project, "Out-of-scope peer")
                    db.execute("""UPDATE windows SET engine='minimax',auto_receive=1,
                               terminal_mode='platform',active_terminal_mode='platform' WHERE id=?""", (window,))
                    db.commit()
                    port = str(urlsplit(base).port)
                    bridge = {"name": "ff_collab", "command": dotnet,
                              "args": [str(candidate), "workbench-mcp", str(state), "--notify-port", port], "env": []}
                    env = dict(os.environ, FF_P0_WINDOW_GRANT=grant, FF_AGENT_PORT=port,
                               FF_DSH_WORKBENCH_ROOT=str(state), FF_DSH_MCP_SERVERS=json.dumps([bridge]),
                               FF_DSH_MODEL=alt, FF_DSH_EFFORT="", FF_DSH_APPROVAL="ask")
                    env.pop("FF_PLATFORM_CONTROL", None)
                    log = root / "terminal.log"
                    entry = [dotnet, candidate, "platform-terminal", "minimax"]
                    with log.open("wb") as output, subprocess.Popen([*entry, "-"], cwd=project, env=env,
                            stdin=subprocess.PIPE, stdout=output, stderr=output) as pane:
                        try:
                            sid = until(lambda: db.execute("SELECT session FROM windows WHERE id=?", (window,)).fetchone()[0])
                            assert sid.startswith("mvs_")
                            pane.stdin.write(b"/approval auto\nhello via workbench\n")
                            pane.stdin.flush()
                            until(lambda: b"isolated MiniMax reply" in log.read_bytes())
                            pane.stdin.write(b"/approval ask\n")
                            pane.stdin.flush()
                            api(f"topics/{topic}/chat", {"text": "MiniMax durable inbox fixture", "targets": [window]})
                            # The direct pane process has no browser PTY owner. Simulate the host offering
                            # this real queued message and keep the actual SSE, claim and receipt endpoints.
                            db.execute("""UPDATE inbox SET native_offer='queued' WHERE target=? AND state='pending'""", (window,))
                            db.commit()
                            api(f"topics/{topic}/chat", {"text": "notification only"})
                            until(lambda: db.execute("SELECT state FROM inbox WHERE target=?", (window,)).fetchone() == ("delivered",))
                            pane.stdin.write(b"/exit\n")
                            pane.stdin.flush()
                            assert pane.wait(timeout=35) == 0, log.read_text(encoding="utf8")[-2000:]
                        finally:
                            if pane.poll() is None:
                                pane.kill()
                    transcript = log.read_text(encoding="utf8")
                    assert "审批 自动" in transcript and "审批 询问" in transcript and "审批策略" not in transcript[-1100:]
                    assert any(request["model"] == "fixture-alt" for request in provider.requests)
                    responses = {str(msg.get("content")) for request in provider.requests for msg in request["messages"]
                                 if msg["role"] == "tool"}
                    assert any(peer in result for result in responses), (responses, transcript[-2400:])
                    assert all(outside not in result for result in responses)
                    replay = subprocess.run([*entry, sid], cwd=project, env=env, input="/exit\n",
                                            text=True, encoding="utf8", capture_output=True, timeout=45)
                    assert replay.returncode == 0 and "hello via workbench" in replay.stdout, (replay.stdout[-1600:], replay.stderr[-1600:])
                    history = api("sessions/minimax" + qs + "&includeBound=true")
                    assert sid in {item["id"] for item in history}
        finally:
            provider.shutdown()
    print("PASS real MiniMax ACP account, model variant, approval, MCP, inbox receipt and old-session replay")


if __name__ == "__main__":
    candidate, cli, scratch = (Path(path).resolve() for path in sys.argv[1:4])
    with tempfile.TemporaryDirectory(prefix="minimax-", dir=scratch) as temp:
        verify(candidate, cli, Path(temp))
