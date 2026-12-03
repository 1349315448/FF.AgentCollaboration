"""Verify database receipts before the engine is allowed to emit model output."""
from contextlib import closing
import hashlib
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import time
from urllib.parse import urlsplit
from uuid import uuid4

from check_platform_drivers import FIXTURE
from check_workbench import host, http


def wait_for(read, timeout=12):
    until = time.monotonic() + timeout
    while time.monotonic() < until:
        if value := read():
            return value
        time.sleep(.005)
    raise AssertionError("receipt or fixture signal did not arrive")


def verify(executable, case, base, state, engine):
    case.mkdir()
    script = case / "fixture.mjs"
    script.write_text(FIXTURE, encoding="utf-8")
    launcher = script
    if os.name == "nt":
        launcher = case / "fixture.cmd"
        launcher.write_text('@echo off\nnode "%~dp0fixture.mjs" %*\n')
    else:
        launcher.chmod(0o700)

    status, topic = http(base,"/api/topics",{"project":str(case),"name":"回执 "+engine})
    assert status == 200, topic
    wid, grant = uuid4().hex, uuid4().hex
    native_id = "ses_"+uuid4().hex if engine=="opencode" else str(uuid4())
    env = dict(os.environ, TEST_DRIVER=engine, TEST_SESSION=native_id, TEST_RPC_RECEIPTS=str(case),
               FF_P0_WINDOW_GRANT=grant, FF_AGENT_PORT=str(urlsplit(base).port), FF_DSH_WORKBENCH_ROOT=str(state),
               FF_DSH_MCP_SERVERS="[]", FF_DSH_MODEL="", FF_DSH_EFFORT="", FF_PLATFORM_RPC_ARGS="[]")
    env.pop("FF_PLATFORM_CONTROL",None)
    env["FF_"+engine.upper()+"_EXE"] = str(launcher)
    entry = ["dotnet",executable] if executable.suffix==".dll" else [executable]
    with closing(sqlite3.connect(state/"workbench.sqlite", timeout=5)) as db, (case/"pane.log").open("wb") as log:
        db.execute("""INSERT INTO windows(id,name,engine,project,session,grant_hash,online,topic_id,
                      auto_receive,receive_mode,terminal_mode,active_terminal_mode)
                      VALUES(?,?,?,?,?,?,1,?,1,'queued','platform','platform')""",
                   (wid,engine,engine,str(case),native_id,hashlib.sha256(grant.encode()).hexdigest().upper(),topic["id"]))
        db.commit()
        def offer(text):
            status, post = http(base,"/api/topics/"+topic["id"]+"/chat",{"text":text,"targets":[wid]})
            assert status == 200, post
            row = db.execute("SELECT id FROM inbox WHERE target=? AND text=?",(wid,text)).fetchone()
            assert row is not None, post
            db.execute("UPDATE inbox SET native_offer='queued',native_offered_at=? WHERE id=?",(int(time.time()),row[0]))
            db.commit()
            return row[0]

        def delivery(message):
            return db.execute("SELECT state FROM inbox WHERE id=?",(message,)).fetchone()[0]

        with subprocess.Popen([*entry,"platform-terminal",engine,native_id],cwd=case,env=env,
                              stdin=subprocess.PIPE,stdout=log,stderr=log) as child:
            kinds = ("user_message_chunk","session_info_update") if engine=="opencode" else ("ack",)
            try:
                for kind in kinds:
                    message=offer("fixture-info-receipt" if kind=="session_info_update" else "fixture-early-receipt")
                    marker=case/(kind+".time")
                    wait_for(lambda: marker.exists() and marker.stat().st_size>0)
                    ack=int(marker.read_text())
                    wait_for(lambda: delivery(message)=="delivered")
                    elapsed=round(time.time_ns()/1_000_000-ack)
                    assert elapsed < 1000, (engine,kind,elapsed)
                    print(f"PASS {engine} {kind}: SQLite delivered in {elapsed} ms while first model frame held",flush=True)
                    (case/(kind+".release")).touch()
                rejected=offer("reject-before-ack")
                wait_for(lambda: delivery(rejected)=="delivery_uncertain")
                print(f"PASS {engine}: rejection before acceptance stays delivery_uncertain",flush=True)
                child.stdin.write(b"/exit\n")
                child.stdin.flush()
                assert child.wait(timeout=10)==0
            finally:
                for kind in kinds:
                    (case/(kind+".release")).touch()
                if child.poll() is None:
                    child.kill()
                    child.wait(timeout=10)


if __name__=="__main__":
    exe=Path(sys.argv[1]).resolve()
    with tempfile.TemporaryDirectory(prefix="ff-receipts-") as folder:
        case=Path(folder)
        with host(exe,case/"state",case) as base:
            for engine in ("codex","zcode","opencode"):
                verify(exe,case/engine,base,case/"state",engine)
