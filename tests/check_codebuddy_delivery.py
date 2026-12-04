"""Verify Windows CodeBuddy ACP interrupt delivery with a local model and an isolated workbench."""
import ctypes
import json
import os
from contextlib import closing
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
from urllib.parse import urlencode, urlsplit
from urllib.request import Request, urlopen
from uuid import uuid4

from check_group_chat import agent
from check_workbench import host, http


def verify(executable, node_entry, case):
    holds = {f"HOLD_TEST_{suffix}": threading.Event() for suffix in ("ONE", "TWO")}
    reached = set()

    class Model(BaseHTTPRequestHandler):
        def log_message(self, *_):
            pass

        def do_POST(self):
            if self.path.endswith("/control"):
                self.send_response(200)
                self.end_headers()
                self.wfile.write(b"{}")
                return
            request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            latest = next((item["content"] for item in reversed(request.get("messages", []))
                           if item["role"] == "user"), "")
            body = json.dumps(latest)
            marker = next((key for key in (*holds, "FIRST_TEST", "AFTER_TEST_ONE", "AFTER_TEST_TWO") if key in body), None)
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.end_headers()

            def send(delta, reason=None):
                packet = {"id":"test", "object":"chat.completion.chunk", "model":"fixture-model",
                          "choices":[{"index":0, "delta":delta, "finish_reason":reason}]}
                self.wfile.write(("data: " + json.dumps(packet) + "\n\n").encode())
                self.wfile.flush()

            try:
                send({"role":"assistant", "content":"FIXTURE_ANSWER"})
                if marker is not None:
                    reached.add(marker)
                if marker in holds:
                    holds[marker].wait(20)
                send({}, "stop")
                self.wfile.write(b"data: [DONE]\n\n")
            except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
                pass

    with ThreadingHTTPServer(("127.0.0.1", 0), Model) as model:
        threading.Thread(target=model.serve_forever, daemon=True).start()
        try:
            profile = case / "codebuddy-profile"
            profile.mkdir()
            endpoint = f"http://127.0.0.1:{model.server_port}/v1"
            (profile / "models.json").write_text(json.dumps({
                "models":[{"id":"fixture-model", "name":"Fixture", "vendor":"OpenAI",
                           "apiKey":"local-fixture-only", "url":endpoint + "/chat/completions"}],
                "availableModels":["fixture-model"],
            }), encoding="utf-8")
            wrapper = case / "codebuddy.cmd"
            wrapper.write_text(f'@echo off\nnode --preserve-symlinks-main "{node_entry}" --model fixture-model %*\n', encoding="utf-8")
            env = {key:value for key,value in os.environ.items()
                   if not key.upper().startswith(("FF_", "CODEBUDDY", "ANTHROPIC", "OPENAI"))}
            env.update(CODEBUDDY_CONFIG_DIR=str(profile), CODEBUDDY_API_KEY="sk-local-fixture-no-service",
                       CODEBUDDY_BASE_URL=endpoint, CODEBUDDY_DISABLE_AUTO_MEMORY="1", DISABLE_AUTOUPDATER="1",
                       DISABLE_TELEMETRY="1", NO_PROXY="127.0.0.1,localhost", USERPROFILE=str(case),
                       LOCALAPPDATA=str(case / "local"), FF_CODEBUDDY_EXE=str(wrapper))
            root = case / "state"
            with host(executable, root, case) as base, closing(sqlite3.connect(root / "workbench.sqlite")) as db:
                status, topic = http(base, "/api/topics", {"project":str(case),"name":"CodeBuddy delivery"})
                assert status == 200, topic
                window, grant = agent(db, topic["id"], case, "CodeBuddy fixture")
                db.execute("""UPDATE windows SET engine='codebuddy',terminal_mode='platform',
                              active_terminal_mode='platform',receive_mode='queued' WHERE id=?""", (window,))
                db.commit()
                status, rejection=http(base,f"/api/windows/{window}/auto-receive",{"mode":"immediate"},"PUT")
                assert status==400 and "断联" in rejection["error"], (status,rejection)
                control = "ff-test-codebuddy-" + uuid4().hex
                env.update(FF_PLATFORM_CONTROL=control, FF_DSH_WORKBENCH_ROOT=str(root),
                           FF_AGENT_PORT=str(urlsplit(base).port), FF_P0_WINDOW_GRANT=grant)
                entry = ["dotnet", executable] if executable.suffix == ".dll" else [executable]
                with subprocess.Popen([*entry, "platform-terminal", "codebuddy", "-"], cwd=case, env=env,
                                      stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                      text=True, encoding="utf-8", errors="replace") as pane:
                    log = []
                    def read_output():
                        for line in pane.stdout:
                            log.append(line)
                    threading.Thread(target=read_output, daemon=True).start()

                    def wait(check):
                        deadline = time.monotonic() + 30
                        while pane.poll() is None and time.monotonic() < deadline:
                            if value := check():
                                return value
                            time.sleep(.05)
                        raise AssertionError((pane.poll(), sorted(reached), log[-15:]))

                    def session():
                        return db.execute("SELECT session FROM windows WHERE id=?", (window,)).fetchone()[0]

                    def type_line(text):
                        pane.stdin.write(text + "\n")
                        pane.stdin.flush()

                    try:
                        session_id = wait(session)
                        type_line("FIRST_TEST")
                        wait(lambda: "FIRST_TEST" in reached and "FIXTURE_ANSWER" in "".join(log))
                        for index, suffix in enumerate(("ONE", "TWO"), start=1):
                            hold, followup = f"HOLD_TEST_{suffix}", f"AFTER_TEST_{suffix}"
                            type_line(hold)
                            wait(lambda:hold in reached)
                            message = uuid4().hex
                            request = Request(f"{base}/api/windows/{window}/messages",
                                              data=urlencode({"id":message, "text":followup}).encode())
                            with urlopen(request, timeout=6) as response:
                                assert json.load(response)["id"] == message
                            with open("\\\\.\\pipe\\" + control, "r+b", buffering=0) as pipe:
                                pipe.write((json.dumps({"Action":"interrupt-send","Id":message}) + "\n").encode())
                                response = json.loads(pipe.readline())
                                assert response["Ok"], response
                            wait(lambda: "".join(log).count("已原位重连会话") == index)
                            holds[hold].set()
                            wait(lambda: followup in reached and db.execute(
                                "SELECT state FROM inbox WHERE id=?", (message,)).fetchone()[0] == "delivered")
                            rendered = "".join(log)
                            assert rendered.count(followup) == 1 and session() == session_id
                        print("PASS CodeBuddy ACP: both priority follow-ups delivered once; session unchanged; automatic receiving off")
                    finally:
                        if pane.poll() is None:
                            try:
                                type_line("/exit")
                                pane.stdin.close()
                                pane.wait(6)
                            except (BrokenPipeError, subprocess.TimeoutExpired):
                                pane.terminate()
        finally:
            for hold in holds.values():
                hold.set()
            model.shutdown()


if __name__ == "__main__":
    if os.name != "nt":
        sys.exit("This test uses the Windows CodeBuddy CLI and named pipe.")
    kernel = ctypes.windll.kernel32
    kernel.SetErrorMode(kernel.GetErrorMode() | 3)
    with tempfile.TemporaryDirectory(prefix="ff-codebuddy-delivery-") as directory:
        verify(Path(sys.argv[1]).resolve(), Path(sys.argv[2]).resolve(), Path(directory).resolve())
