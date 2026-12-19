"""Verify protocol error payloads, rendered terminal output and durable delivery receipts."""
from contextlib import closing, contextmanager
from datetime import datetime, timezone
from hashlib import sha256
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
from queue import Empty, Queue
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from uuid import uuid4

from check_claude_platform import FIXTURE as CLAUDE
from check_platform_drivers import FIXTURE
from check_workbench import host, http


@contextmanager
def capture_transcript(base, options=None):
    latest, statuses = {}, []
    wakeups=Queue()

    class Relay(BaseHTTPRequestHandler):
        protocol_version="HTTP/1.1"

        def log_message(self, *_):
            pass

        def do_GET(self):
            self.forward()

        def read_body(self):
            if self.headers.get("Transfer-Encoding")!="chunked":
                return self.rfile.read(int(self.headers.get("Content-Length", "0")))
            result=bytearray()
            while count := int(self.rfile.readline(), 16):
                result.extend(self.rfile.read(count))
                self.rfile.readline()
            self.rfile.readline()
            return bytes(result)

        def do_POST(self):
            body = self.read_body()
            if self.path.startswith("/api/agent/platform-terminal/"):
                if self.path.endswith("/transcript"):
                    batch = json.loads(body)
                    assert "fake-wire-secret" not in json.dumps(batch)
                    if batch["reset"]:
                        latest.clear()
                    latest.update((entry["id"], entry) for entry in batch["entries"])
                if self.path.endswith("/status"):
                    statuses.append(json.loads(body))
                if self.path.endswith("/options") and options is not None:
                    options.update(json.loads(body))
                self.send_response(204)
                self.end_headers()
                return
            self.forward(body or None)

        def forward(self, body=None):
            headers = {name: value for name, value in self.headers.items()
                       if name.lower() not in ("host","transfer-encoding","content-length")}
            if self.path.endswith("/native-inbox"):
                # The real host's durable inbox is still used for claims and receipts.
                # Limit the stream to wakeups for this standalone pane.
                self.send_response(200)
                self.send_header("Content-Type", "text/event-stream")
                self.send_header("Connection", "close")
                self.close_connection=True
                self.end_headers()
                while True:
                    try:
                        if not wakeups.get(timeout=20):
                            break
                        self.wfile.write(b"data: 00000000000000000000000000000001\n\n")
                        self.wfile.flush()
                    except (Empty, BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
                        break
                return
            try:
                response = urlopen(Request(base+self.path, body, headers, method=self.command), timeout=6)
            except HTTPError as error:
                response = error
            with response:
                payload = response.read()
                self.send_response(response.code)
                self.send_header("Content-Type", response.headers.get("Content-Type", "application/json"))
                self.send_header("Content-Length",str(len(payload)))
                self.end_headers()
                self.wfile.write(payload)

    with ThreadingHTTPServer(("127.0.0.1", 0), Relay) as relay:
        threading.Thread(target=relay.serve_forever, daemon=True).start()
        try:
            yield relay.server_port, latest, statuses, wakeups
        finally:
            wakeups.put(False)
            relay.shutdown()


def wait(read, description):
    deadline = time.monotonic()+12
    while time.monotonic() < deadline:
        if value := read():
            return value
        time.sleep(.025)
    raise AssertionError(description)


def verify(executable, case, base, state, engine, startup=False):
    case.mkdir()
    fixture = case/"fixture.mjs"
    fixture.write_text(CLAUDE if engine=="claude" else FIXTURE, encoding="utf-8")
    launcher = fixture
    if os.name=="nt":
        launcher=case/"fixture.cmd"
        launcher.write_text('@echo off\nnode "%~dp0fixture.mjs" %*\n', encoding="ascii")
    else:
        launcher.chmod(0o700)
    native=uuid4().hex
    sid="ses_"+native if engine=="opencode" else str(uuid4())
    wid, grant = uuid4().hex, uuid4().hex
    status, topic = http(base,"/api/topics",{"project":str(case),"name":case.name})
    assert status==200, topic
    release=case/"retry"
    with closing(sqlite3.connect(state/"workbench.sqlite",timeout=5)) as db, \
         capture_transcript(base) as (port, entries, statuses, wakeups):
        db.execute("""INSERT INTO windows(id,name,engine,project,session,grant_hash,online,topic_id,auto_receive,
                     receive_mode,terminal_mode,active_terminal_mode) VALUES(?,?,?,?,?,?,1,?,1,'queued','platform','platform')""",
                   (wid,engine,engine,str(case),sid,sha256(grant.encode()).hexdigest().upper(),topic["id"]))
        db.commit()
        env=dict(os.environ,TEST_DRIVER=engine,TEST_SESSION=sid,FF_P0_WINDOW_GRANT=grant,FF_AGENT_PORT=str(port),
                 FF_DSH_WORKBENCH_ROOT=str(state),FF_PLATFORM_CONTROL="test-error-"+uuid4().hex,
                 FF_DSH_MODEL="",FF_DSH_EFFORT="",FF_DSH_MCP_SERVERS="[]",FF_PLATFORM_RPC_ARGS="[]",
                 CLAUDE_CONFIG_DIR=str(case/"claude"),DSH_HOME=str(case/"dsh"),DEEPSEEK_API_KEY="fixture-dsh-key",
                 TEST_PROTOCOL_ERRORS="startup" if startup else str(release))
        env["FF_"+engine.upper()+"_EXE"]=str(launcher)
        entry=["dotnet",executable] if executable.suffix==".dll" else [executable]
        logfile=case/"pane.log"

        def send(text, expect):
            code, post=http(base,f"/api/topics/{topic['id']}/chat",{"text":text,"targets":[wid]})
            assert code==200, post
            db.execute("UPDATE inbox SET native_offer='queued',native_offered_at=? WHERE target=? AND text=?",
                       (int(time.time()),wid,text))
            db.commit()
            wakeups.put(True)
            if expect:
                wait(lambda: db.execute("SELECT state FROM inbox WHERE target=? AND text=?",(wid,text)).fetchone()==(expect,),
                     "unexpected receipt "+text)

        def turn(text, complete=True):
            return next((item for item in entries.copy().values()
                         if (item.get("input") or {}).get("text")==text and
                         item.get("inProgress")== (not complete)), None)

        with logfile.open("wb") as log, subprocess.Popen([*entry,"platform-terminal",engine,sid],cwd=case,env=env,
                  stdin=subprocess.PIPE,stdout=log,stderr=log) as child:
            try:
                if startup:
                    assert child.wait(timeout=15)!=0
                    failure=next(item["detail"] for item in statuses if item.get("phase")=="startup-failed")
                    assert "429" in failure and "23:47" in failure and "fake-wire-secret" not in failure, failure
                    print("PASS startup preserves error and reset hint in authenticated pane status")
                    return
                send("failure-after-ack","delivered")
                failure=wait(lambda: turn("failure-after-ack"),"missing completed turn")
                def utc(key):
                    value=failure[key]
                    assert value.endswith("+00:00"),value
                    return datetime.fromisoformat(value[:-6][:26]+value[-6:])
                started,completed=(utc(key) for key in ("startedAtUtc","completedAtUtc"))
                assert started.tzinfo==timezone.utc and completed.tzinfo==timezone.utc and started<=completed
                detail=failure["error"]
                assert "[429]" in detail and "23:47 UTC+8. Choose another model." in detail, failure
                assert "fake-wire-secret" not in detail and failure["answer"]=="PARTIAL_OUTPUT", failure
                if engine=="claude":
                    assert {"text":"[503] server_error","willRetry":True} in failure["notices"], failure
                if engine!="claude":
                    send("failure-before-ack","delivery_uncertain")
                    rejected=wait(lambda: turn("failure-before-ack"),"missing rejected request")
                    assert "[429]" in rejected["error"] and not rejected.get("answer"), rejected
                if engine=="codex":
                    send("no-error-detail","delivered")
                    unexplained=wait(lambda: turn("no-error-detail"),"missing unexplained failure")
                    assert unexplained["error"]=="引擎未提供错误详情。", unexplained
                    send("retry-fixture","delivered")
                    notices=wait(lambda: (turn("retry-fixture",False) or {}).get("notices"),"missing retry notice")
                    running=turn("retry-fixture",False)
                    assert running["startedAtUtc"] and running.get("completedAtUtc") is None
                    assert running["noticesBeforeOutput"]==0, running
                    retry=notices[-1]
                    assert retry["willRetry"] and retry["text"]=="[503] Temporary upstream error", retry
                    release.with_suffix(".release").touch()
                    recovered=wait(lambda: turn("retry-fixture"),"missing recovered turn")
                    assert not recovered.get("error") and recovered["answer"]=="Recovered response quoting HTTP 429", recovered
                    assert recovered["notices"][-1]==retry, recovered
                    assert recovered["noticesBeforeOutput"]==1, recovered
                    assert recovered["startedAtUtc"]==running["startedAtUtc"] and recovered["completedAtUtc"]>=running["startedAtUtc"]
                child.stdin.write(b"/exit\n")
                child.stdin.flush()
                result=child.wait(timeout=10)
                output=logfile.read_text(encoding="utf-8")
                assert result==0, (result,output[-2500:])
                assert "本轮未完成" in output and "23:47" in output and "fake-wire-secret" not in output, output[-1500:]
                assert "FOREIGN_TURN_ERROR" not in output
                print(f"PASS {engine} engine error, transcript, terminal output and receipt")
                if engine=="codex" and os.environ.get("FF_PLATFORM_ERROR_UI")=="1":
                    status, selected=http(base,"/api/project",{"path":str(case)},"PUT")
                    assert status<300, (status,selected)
                    capture=case/"transcript.json"
                    capture.write_text(json.dumps(sorted(entries.values(),key=lambda item:item["id"])),encoding="utf-8")
                    subprocess.run(["node",Path(__file__).with_name("check_platform_error_ui.cjs"),base,wid,capture],
                                   check=True,timeout=145)
            finally:
                if child.poll() is None:
                    child.kill()
                    child.wait(timeout=10)


if __name__=="__main__":
    executable=Path(sys.argv[1]).resolve()
    engines=sys.argv[2:] or ["codex","traecli","zcode","claude","qwen","opencode","copilot","codebuddy","qoder","antigravity","dsh","startup"]
    with tempfile.TemporaryDirectory(prefix="ff-errors-") as folder:
        case=Path(folder)
        with host(executable,case/"state",case) as base:
            for engine in engines:
                verify(executable,case/engine,base,case/"state","codex" if engine=="startup" else engine,
                       startup=engine=="startup")
