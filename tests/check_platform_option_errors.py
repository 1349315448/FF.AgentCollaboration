"""Run the real platform terminal, its control pipe and a fixture Codex app-server."""
from contextlib import closing, contextmanager
import json
import os
from pathlib import Path
import socket
import sqlite3
import subprocess
import sys
import tempfile
import time
from uuid import uuid4

from check_collaboration import entry
from check_group_chat import agent
from check_platform_errors import capture_transcript, wait
from check_workbench import host, http


FIXTURE = r"""
import assert from "node:assert/strict";
import readline from "node:readline";
const sid=process.env.TEST_SESSION;
const levels=["low","medium","high","xhigh","max","ultra"];
const models=["sol-fixture","small","reject-model","unconfirmed-model","wrong-session","unsafe-model","companion-model"].map(id=>({
  id,displayName:id,supportedReasoningEfforts:(id==="small" ? ["low"] : levels).map(reasoningEffort=>({reasoningEffort})),
}));
let model="sol-fixture",effort="low",wrong=false;
const marker="sk-fixture-option-credential-0001";
let unsafe=null;
const settingsNotice=(model,effort)=>console.log(JSON.stringify({
  method:"thread/settings/updated",params:{threadId:sid,threadSettings:{model,effort}}
}));
models.find(item=>item.id==="small").model="provider-small";
for await(const line of readline.createInterface({input:process.stdin})) {
  const {id,method,params}=JSON.parse(line);
  if (id===undefined) continue;
  const reply=result=>console.log(JSON.stringify({id,result}));
  const error=message=>console.log(JSON.stringify({id,error:{code:-32602,message}}));
  if (method==="initialize") reply({userAgent:"fixture"});
  else if (method==="model/list") reply({data:models});
  else if (method==="thread/settings/update") {
    assert.equal(params.threadId,sid);
    unsafe=null;
    if(params.model==="reject-model") error("Model has been retired. X-FF-Window-Grant: "+process.env.TEST_MASK);
    else if(params.effort==="medium") error("Provider disabled medium reasoning. Authorization: Bearer fixture-access-token");
    else if (params.model==="unsafe-model" || params.model==="companion-model" || params.effort==="high") {
      wrong=false;
      unsafe=params.model==="unsafe-model" ? {model:marker,reasoningEffort:"max"} :
        params.model==="companion-model" ? {model:params.model,reasoningEffort:marker} :
        {model:"provider-small",reasoningEffort:"Authorization: Bearer fixture-access-token"};
      settingsNotice("provider-small","max");
      reply({});
    } else {
      wrong=params.model==="wrong-session";
      if(params.model && !wrong && params.model!=="unconfirmed-model") {
        model=params.model;
        effort="low";
      }
      effort=params.effort??effort;
      reply({});
    }
  }
  else if (method==="thread/resume") {
    assert.equal(params.threadId,sid);
    assert.equal(params.model,undefined);
    if (unsafe) {
      reply({thread:{id:sid,turns:[]},...unsafe});
      settingsNotice("provider-small","max");
    } else reply({thread:{id:wrong?"unrelated-session":sid,turns:[]},model,reasoningEffort:effort});
  } else if (method==="turn/start") {
    if (params.input.some(item=>item.text?.includes("check independent settings"))) {
      settingsNotice(marker,"max");
      settingsNotice("sol-fixture","ultra");
    }
    reply({turn:{id:"probe-turn"}});
    console.log(JSON.stringify({method:"turn/completed",params:{threadId:sid,turn:{id:"probe-turn",status:"completed"}}}));
  } else assert.fail(method);
}
"""


@contextmanager
def connection(name):
    if os.name == "nt":
        with open("\\\\.\\pipe\\" + name, "r+b", buffering=0) as stream:
            yield stream
    else:
        with socket.socket(socket.AF_UNIX) as pipe:
            pipe.settimeout(8)
            pipe.connect(str(Path(tempfile.gettempdir()) / ("CoreFxPipe_" + name)))
            with pipe.makefile("rwb", buffering=0) as stream:
                yield stream


def verify(exe, case, verify_unsafe=False):
    root = case / "state"
    fixture = case / "fixture.mjs"
    fixture.write_text(FIXTURE, encoding="utf8")
    if os.name == "nt":
        launcher = case / "fixture.cmd"
        launcher.write_text('@echo off\nnode "%~dp0fixture.mjs" %*\n', encoding="ascii")
    else:
        launcher = case / "fixture"
        launcher.write_text('#!/bin/sh\nexec node "$(dirname "$0")/fixture.mjs" "$@"\n', encoding="ascii")
        launcher.chmod(0o700)
    class Options(dict):
        def __init__(self):
            super().__init__()
            self.reports = []

        def update(self, report):
            self.reports.append(report)
            super().update(report)

    options = Options()
    with host(exe, root, case) as base, closing(sqlite3.connect(root / "workbench.sqlite")) as db, \
         capture_transcript(base, options) as (port, entries, statuses, _):
        code, topic = http(base, "/api/topics", {"project": str(case), "name": "平台设置测试"})
        assert code == 200, topic
        wid, grant = agent(db, topic["id"], case, "Codex")
        sid = str(uuid4())
        db.execute("UPDATE windows SET active_terminal_mode='platform',terminal_mode='platform',session=? WHERE id=?", (sid,wid))
        db.executescript("""
            CREATE TABLE option_write_audit(model TEXT, effort TEXT, display TEXT);
            CREATE TRIGGER audit_options AFTER UPDATE OF model, effort, session_model ON windows
            BEGIN INSERT INTO option_write_audit VALUES(NEW.model,NEW.effort,NEW.session_model); END;
        """)
        db.commit()
        pipe = "ff-options-" + uuid4().hex
        env = dict(os.environ, TEST_SESSION=sid, TEST_MASK=grant, FF_CODEX_EXE=str(launcher), FF_PLATFORM_CONTROL=pipe,
                   FF_AGENT_PORT=str(port), FF_P0_WINDOW_GRANT=grant, FF_DSH_WORKBENCH_ROOT=str(root),
                   FF_DSH_MODEL="", FF_DSH_EFFORT="", FF_DSH_MCP_SERVERS="[]", FF_PLATFORM_RPC_ARGS="[]")
        logfile = case / "terminal.log"
        with logfile.open("wb") as log, subprocess.Popen(
            [*entry(exe), "platform-terminal", "codex", sid], cwd=case, env=env, stdin=subprocess.PIPE, stdout=log, stderr=log,
        ) as pane:
            try:
                wait(lambda: options.get("currentModel") == "sol-fixture", "Codex did not report options")
                assert [item["value"] for item in options["efforts"]] == ["low","medium","high","xhigh","max","ultra"], options

                def control(**change):
                    deadline = time.monotonic() + 10
                    while True:
                        try:
                            with connection(pipe) as stream:
                                stream.write((json.dumps({"Action": "options", **change}) + "\n").encode())
                                return json.loads(stream.readline())
                        except (FileNotFoundError, ConnectionRefusedError):
                            if time.monotonic() >= deadline:
                                raise
                            time.sleep(.025)

                def reject(label, reason, **change):
                    reply = control(**change)
                    assert not reply["Ok"] and reply["Error"].startswith(label + "未确认："), reply
                    assert reason in reply["Error"] and grant not in reply["Error"], reply
                    assert "fixture-access-token" not in reply["Error"], reply
                    return reply["Error"]

                reject("启动模型", "当前会话未包含该模型", Model="absent")
                reject("推理档位", "当前模型不支持", Effort="absent")
                reason = reject("启动模型", "[-32602] Model has been retired", Model="reject-model")
                assert "[已隐藏]" in reason
                reason = reject("推理档位", "[-32602] Provider disabled medium reasoning", Effort="medium")
                assert "[已隐藏]" in reason
                reject("启动模型", "当前值：sol-fixture", Model="unconfirmed-model")
                reject("启动模型", "原厂 RPC 返回了其他会话", Model="wrong-session")
                assert options["currentModel"] == "sol-fixture" and options["currentEffort"] == "low"
                if verify_unsafe:
                    audit = lambda: db.execute("SELECT * FROM option_write_audit ORDER BY rowid").fetchall()
                    before = audit()
                    assert before[-1] == ("sol-fixture","low","sol-fixture")
                    marker = "sk-fixture-option-credential-0001"
                    reason = reject("启动模型", "当前值：[已隐藏]", Model="unsafe-model")
                    assert marker not in reason
                    reason = reject("推理档位", "Authorization: [已隐藏]", Effort="high")
                    assert marker not in reason
                    reject("启动模型", "引擎未确认该选项", Model="companion-model")
                    # Starting a turn consumes the delayed settings notification left in the stdio pipe.
                    pane.stdin.write(b"check delayed settings\n")
                    pane.stdin.flush()
                    wait(lambda: any((item.get("input") or {}).get("text")=="check delayed settings" and
                        not item["inProgress"] for item in list(entries.values())), "turn did not finish")
                    assert audit() == before, "an unconfirmed value reached SQLite"
                    assert all((item["currentModel"],item["currentEffort"]) == ("sol-fixture","low") for item in options.reports)
                    assert marker not in json.dumps(options.reports) and "fixture-access-token" not in json.dumps(options.reports)
                    print("PASS refused model/effort, unsafe companion and delayed notifications preserve persisted and reported options")
                for effort in ("xhigh", "max", "ultra"):
                    reply = control(Effort=effort)
                    assert reply["Ok"], reply
                    wait(lambda: options.get("currentEffort") == effort, "effort was not confirmed")
                assert control(Model="small")["Ok"]
                wait(lambda: options.get("currentModel") == "small", "second model was not confirmed")
                assert [item["value"] for item in options["efforts"]] == ["low"]
                wait(lambda: db.execute("SELECT model,effort FROM windows WHERE id=?",(wid,)).fetchone()==("small","low"),
                     "confirmed alias and effort were not saved")
                reject("推理档位", "当前模型不支持", Effort="xhigh")
                if verify_unsafe:
                    before = audit()
                    pane.stdin.write(b"check independent settings\n")
                    pane.stdin.flush()
                    wait(lambda: (options.get("currentModel"),options.get("currentEffort")) == ("sol-fixture","ultra"),
                         "valid unsolicited settings were not synchronized")
                    wait(lambda: len(audit())>len(before), "valid unsolicited settings were not saved")
                    assert audit()[len(before):] == [("sol-fixture","ultra","sol-fixture")]
                    assert marker not in json.dumps(options.reports)
                    print("PASS independently confirmed settings sync while invalid notification values are discarded")
                print("PASS model/effort notices, redacted RPC details, unconfirmed responses, six reported levels and xhigh/max/ultra")
            except BaseException:
                print(logfile.read_text(encoding="utf8", errors="replace")[-4500:], statuses[-2:])
                raise
            finally:
                pane.stdin.close()
                try:
                    pane.wait(timeout=6)
                except subprocess.TimeoutExpired:
                    pane.terminate()
                    pane.wait(timeout=6)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="ff-options-") as folder:
        verify(Path(sys.argv[1]).resolve(), Path(folder), verify_unsafe=True)
