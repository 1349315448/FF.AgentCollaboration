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
const models=["sol-fixture","small","reject-model","unconfirmed-model","wrong-session"].map(id=>({
  id,displayName:id,supportedReasoningEfforts:(id==="small" ? ["low"] : levels).map(reasoningEffort=>({reasoningEffort})),
}));
let model="sol-fixture",effort="low";
for await(const line of readline.createInterface({input:process.stdin})) {
  const {id,method,params}=JSON.parse(line);
  if (id===undefined) continue;
  const reply=result=>console.log(JSON.stringify({id,result}));
  const error=message=>console.log(JSON.stringify({id,error:{code:-32602,message}}));
  if (method==="initialize") reply({userAgent:"fixture"});
  else if (method==="model/list") reply({data:models});
  else if (method==="thread/resume") {
    assert.equal(params.threadId,sid);
    const next=params.config?.model_reasoning_effort;
    if (params.model==="reject-model") error("Model has been retired. X-FF-Window-Grant: "+process.env.TEST_MASK);
    else if (next==="medium") error("Provider disabled medium reasoning. Authorization: Bearer fixture-access-token");
    else if (params.model==="wrong-session") reply({thread:{id:"unrelated-session"}});
    else {
      if (params.model && params.model!=="unconfirmed-model") model=params.model;
      effort=next ?? "low";
      reply({thread:{id:sid,turns:[]},model,reasoningEffort:effort});
    }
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


def verify(exe, case):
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
    options = {}
    with host(exe, root, case) as base, closing(sqlite3.connect(root / "workbench.sqlite")) as db, \
         capture_transcript(base, options) as (port, _, statuses, _):
        code, topic = http(base, "/api/topics", {"project": str(case), "name": "平台设置测试"})
        assert code == 200, topic
        wid, grant = agent(db, topic["id"], case, "Codex")
        sid = str(uuid4())
        db.execute("UPDATE windows SET active_terminal_mode='platform',terminal_mode='platform',session=? WHERE id=?", (sid,wid))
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
                reject("启动模型", "引擎未确认该选项", Model="unconfirmed-model")
                reject("启动模型", "原厂 RPC 返回了其他会话", Model="wrong-session")
                assert options["currentModel"] == "sol-fixture" and options["currentEffort"] == "low"
                for effort in ("xhigh", "max", "ultra"):
                    reply = control(Effort=effort)
                    assert reply["Ok"], reply
                    wait(lambda: options.get("currentEffort") == effort, "effort was not confirmed")
                assert control(Model="small")["Ok"]
                wait(lambda: options.get("currentModel") == "small", "second model was not confirmed")
                assert [item["value"] for item in options["efforts"]] == ["low"]
                reject("推理档位", "当前模型不支持", Effort="xhigh")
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
        verify(Path(sys.argv[1]).resolve(), Path(folder))
