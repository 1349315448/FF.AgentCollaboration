"""Exercise the Claude NDJSON process against a private workbench and transcript."""
from contextlib import closing
import hashlib
import json
import os
from pathlib import Path
import re
import sqlite3
import subprocess
import time
from urllib.parse import urlsplit
from uuid import uuid4

from check_dsh_tui import interrupt
from check_workbench import host, http


FIXTURE=r"""#!/usr/bin/env node
import fs from "node:fs";
import path from "node:path";
import assert from "node:assert/strict";
import readline from "node:readline";
const cli=process.argv.slice(2);
if(cli.includes("--help")) { console.log("--input-format --output-format --include-partial-messages --replay-user-messages");process.exit(0); }
for(const flag of ["--include-partial-messages","--replay-user-messages","--permission-prompt-tool"]) assert(cli.includes(flag));
const arg=key=>cli[cli.indexOf(key)+1];
const sid=cli.includes("--resume")?arg("--resume"):arg("--session-id");
assert(sid && arg("--permission-prompt-tool")==="stdio");
const trace=path.join(process.env.CLAUDE_CONFIG_DIR,"projects",process.cwd().replace(/[^a-zA-Z0-9]/g,"-"));
fs.mkdirSync(trace,{recursive:true});
const emit=x=>console.log(JSON.stringify({...x,session_id:sid}));
const block=(type,text)=>emit({type:"stream_event",event:{type:"content_block_delta",index:0,delta:type==="thinking_delta"?{type,thinking:text}:{type,text}}});
const save=(type,text)=>fs.appendFileSync(path.join(trace,sid+".jsonl"),JSON.stringify({type,sessionId:sid,cwd:process.cwd(),message:{content:[{type:"text",text}]}})+"\n");
let permission=false;
for await(const line of readline.createInterface({input:process.stdin})){
 const m=JSON.parse(line);
 if(m.type==="control_request"){
   emit({type:"control_response",response:{subtype:"success",request_id:m.request_id,response:{}}});
   if(m.request.subtype==="interrupt") emit({type:"result",subtype:"success",is_error:false});
 }else if(m.type==="user"){
   const text=m.message.content[0].text;
   save("user",text);
   emit({...m,isReplay:true});
   if(process.env.TEST_PROTOCOL_ERRORS){
     emit({type:"system",subtype:"api_retry",attempt:1,max_retries:2,retry_delay_ms:15,error_status:503,error:"server_error"});
     block("text_delta","PARTIAL_OUTPUT");
     emit({type:"assistant",error:"rate_limit",message:{content:[{type:"text",text:"Claude fallback error"}]}});
     emit({type:"result",subtype:"error_during_execution",is_error:true,api_error_status:429,
       errors:["Provider cannot complete this request.\nAvailable again at 23:47 UTC+8. Choose another model.\nAuthorization: Bearer fake-wire-secret"]});
     continue;
   }
   if(process.env.TEST_PLATFORM_STEER) {
     if(text.includes("steer-follow-up")) fs.writeFileSync(process.env.TEST_PLATFORM_STEER,"accepted");
     continue;
   }
   if(text.includes("cancel-stream")) { block("text_delta","CLAUDE_WAIT_CANCEL"); continue; }
   if(text.includes("ask-tool")){
     block("thinking_delta","CLAUDE_THINKING_BODY");
     emit({type:"stream_event",event:{type:"content_block_start",index:0,content_block:{type:"tool_use",id:"tool",name:"Read"}}});
     emit({type:"control_request",request_id:"permit",request:{subtype:"can_use_tool",tool_name:"Read",input:{file_path:"fixture.txt"}}});
     permission=true;
     continue;
   }
   block("text_delta","CLAUDE_CONTINUED");
   save("assistant","CLAUDE_CONTINUED");
   emit({type:"result",subtype:"success",is_error:false});
 }else if(m.type==="control_response" && permission){
   assert.equal(m.response.response.behavior,"allow");
   emit({type:"user",message:{content:[{type:"tool_result",tool_use_id:"tool",is_error:true,content:"fixture-tool-error"}]}});
   block("text_delta","CLAUDE_ANSWER");
   save("assistant","CLAUDE_ANSWER");
   emit({type:"result",subtype:"success",is_error:false,modelUsage:{sonnet:{inputTokens:100,outputTokens:20,contextWindow:1000}}});
 }
}
"""


def verify(executable, case):
    case.mkdir()
    script=case/"claude-fixture.mjs"
    script.write_text(FIXTURE,encoding="utf-8")
    launcher=script
    if os.name=="nt":
        launcher=case/"claude-fixture.cmd"
        launcher.write_text('@echo off\nnode "%~dp0claude-fixture.mjs" %*\n')
    else:
        launcher.chmod(0o700)
    state=case/"state"
    config=case/"claude-home"
    wid,grant=uuid4().hex,uuid4().hex
    with host(executable,state,case) as base, closing(sqlite3.connect(state/"workbench.sqlite")) as db:
        status,topic=http(base,"/api/topics",{"name":"Claude 平台终端","project":str(case)})
        assert status==200,topic
        db.execute("""INSERT INTO windows(id,name,engine,project,grant_hash,online,topic_id,active_terminal_mode)
                      VALUES(?,?,'claude',?,?,1,?,'platform')""",(wid,"Claude fixture",str(case),
                   hashlib.sha256(grant.encode()).hexdigest().upper(),topic["id"]))
        db.commit()
        env=dict(os.environ,FF_CLAUDE_EXE=str(launcher),CLAUDE_CONFIG_DIR=str(config),
                 FF_P0_WINDOW_GRANT=grant,FF_AGENT_PORT=str(urlsplit(base).port),FF_DSH_WORKBENCH_ROOT=str(state))
        env.pop("FF_PLATFORM_CONTROL",None)
        launch={}
        if os.name=="nt":
            startup=subprocess.STARTUPINFO()
            startup.dwFlags|=subprocess.STARTF_USESHOWWINDOW
            startup.wShowWindow=subprocess.SW_HIDE
            launch.update(creationflags=subprocess.CREATE_NEW_CONSOLE,startupinfo=startup)
        entry=["dotnet",str(executable)] if executable.suffix==".dll" else [str(executable)]
        pathlog=case/"claude-pane.log"
        session="-"
        for resume in (False,True):
            with pathlog.open("wb") as output,subprocess.Popen([*entry,"platform-terminal","claude",session],cwd=case,env=env,
                    stdin=subprocess.PIPE,stdout=output,stderr=output,**launch) as pane:
                def wait(marker):
                    deadline=time.monotonic()+15
                    while time.monotonic()<deadline:
                        text=pathlog.read_text(encoding="utf-8",errors="replace")
                        if marker in text: return text
                        assert pane.poll() is None,text[-1800:]
                        time.sleep(.05)
                    raise AssertionError((marker,text[-1800:]))
                def send(text):
                    pane.stdin.write((text+"\n").encode())
                    pane.stdin.flush()
                try:
                    wait("claude >")
                    session=db.execute("SELECT session FROM windows WHERE id=?",(wid,)).fetchone()[0]
                    assert session and session!="-"
                    if resume:
                        assert "CLAUDE_ANSWER" in wait("以上为历史对话")
                    else:
                        send("ask-tool")
                        wait("工具审批")
                        send("y")
                        assert "fixture-tool-error" in wait("CLAUDE_ANSWER")
                        send("/trace")
                        wait("CLAUDE_THINKING_BODY")
                        send("/model opus")
                        wait("✓ opus")
                        send("/effort high")
                        wait("✓ high")
                        send("cancel-stream")
                        wait("CLAUDE_WAIT_CANCEL")
                        interrupt(pane)
                        send("after interrupt")
                        wait("CLAUDE_CONTINUED")
                    send("/exit")
                    assert pane.wait(timeout=10)==0
                finally:
                    if pane.poll() is None: pane.kill()
    print("PASS Claude stream-json: new/resume, approval, thought, tool failure, hot options, cancellation, continuation")
