"""Exercise dsh-pane interactive commands, streaming, permission and cancellation without a paid model."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from contextlib import closing
import hashlib
import json
import os
from pathlib import Path
import signal
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
from uuid import uuid4
from check_workbench import host, http


class NoInbox(BaseHTTPRequestHandler):
    def log_message(self, *_): pass
    def do_GET(self):
        self.send_response(403)
        self.end_headers()
    def do_POST(self):
        assert self.path.endswith("/commands/receive_message"), self.path
        self.rfile.read(int(self.headers.get("Content-Length", 0)))
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", "4")
        self.end_headers()
        self.wfile.write(b"null")


def interrupt(pane):
    if os.name != "nt":
        pane.send_signal(signal.SIGINT)
        return
    # Target only the fixture's private console. Ignore Ctrl+C in the helper.
    helper = ("import sys,ctypes,time; k=ctypes.windll.kernel32; k.FreeConsole(); "
              "assert k.AttachConsole(int(sys.argv[1])),k.GetLastError(); "
              "assert k.SetConsoleCtrlHandler(None,True); assert k.GenerateConsoleCtrlEvent(0,0); time.sleep(.3)")
    subprocess.run([sys.executable, "-c", helper, str(pane.pid)],check=True,timeout=5)


def verify(exe, folder):
    fixture = folder / "fixture.mjs"
    fixture.write_text("""#!/usr/bin/env node
import readline from 'node:readline';
let sid, turn, model='flash', effort='low', permission=0;
const emit=x=>console.log(JSON.stringify({jsonrpc:'2.0',...x}));
const reply=(id,result)=>emit({id,result});
const state=()=>({configOptions:[{id:'model',currentValue:model,options:[{group:'fixture',options:
  ['flash','pro'].map(v=>({name:v.toUpperCase(),value:v}))}]},{id:'reasoning_effort',currentValue:effort,
  options:['low','high'].map(v=>({name:v,value:v}))}]});
const notice=update=>emit({method:'session/update',params:{sessionId:sid,update}});
for await(const line of readline.createInterface({input:process.stdin})){
  let {method,id,params:p,result}=JSON.parse(line);
  if(method==='initialize') reply(id,{protocolVersion:1,agentCapabilities:{sessionCapabilities:{resume:{}}}});
  if(method==='session/resume') {sid=p.sessionId; reply(id,state());}
  if(method==='session/set_config_option'){if(p.configId==='model')model=p.value;else effort=p.value;reply(id,state());}
  if(method==='session/close'){reply(id,{});break;}
  if(method==='session/prompt'){
    turn=id;
    notice({sessionUpdate:'usage_update',used:8400,size:10000});
    if(p.prompt[0].text.includes('run until cancel')){
      notice({sessionUpdate:'agent_message_chunk',content:{text:'WAITING_FOR_CANCEL'}});continue;
    }
    for(const text of ['first','\\nsecond'])notice({sessionUpdate:'agent_thought_chunk',content:{text}});
    notice({sessionUpdate:'tool_call',title:'fixture tool',toolCallId:'t',rawInput:{path:'sample',token:'private-fixture-key'}});
    emit({id:++permission+1000,method:'session/request_permission',params:{sessionId:sid,toolCall:{title:'fixture tool'},
       options:[{kind:'allow_once',optionId:'once'},{kind:'allow_always',optionId:'always'}]}});
  }
  if(!method && id>=1000 && turn && result?.outcome.outcome==='selected'){
    notice({sessionUpdate:'tool_call_update',toolCallId:'t',status:'completed',content:[]});
    notice({sessionUpdate:'agent_message_chunk',content:{text:'decision='+result.outcome.optionId}});
    reply(turn,{stopReason:'end_turn'}); turn=0;
  }
  if(method==='session/cancel' && p.sessionId===sid && turn){
    notice({sessionUpdate:'agent_message_chunk',content:{text:'CANCEL_RECEIVED'}});
    reply(turn,{stopReason:'cancelled'});turn=0;
  }
}
""", encoding="utf-8")
    fixture.chmod(0o755)
    launcher=fixture
    if os.name=="nt":
        launcher=folder/"dsh-fixture.cmd"
        launcher.write_text('@echo off\nnode "%~dp0fixture.mjs" %*\n')
    session, grant = str(uuid4()), uuid4().hex
    root = folder / "workbench-state"
    with host(str(exe), root, folder) as url:
        topic = http(url,"/api/topics",{"name":"dsh display","project":str(folder)})[1]["id"]
    with closing(sqlite3.connect(root/"workbench.sqlite")) as db:
        db.execute("INSERT INTO windows(id,name,engine,project,session,grant_hash,online,topic_id) VALUES(?,?,'dsh',?,?,?,1,?)",
                   (uuid4().hex,"dsh display",str(folder),session,hashlib.sha256(grant.encode()).hexdigest().upper(),topic))
        db.commit()
    server = ThreadingHTTPServer(("127.0.0.1", 0), NoInbox)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    env = dict(os.environ, FF_DSH_EXE=str(launcher), DSH_HOME=str(folder), FF_P0_WINDOW_GRANT=grant, FF_DSH_WORKBENCH_ROOT=str(root),
               FF_AGENT_PORT=str(server.server_port), FF_DSH_APPROVAL="ask", FF_DSH_MODEL="pro",
               FF_DSH_EFFORT="high", DEEPSEEK_BASE_URL="http://127.0.0.1:1", DEEPSEEK_API_KEY="private-fixture-key",
               TEMP=str(folder), TMP=str(folder))
    env.pop("FF_DSH_MCP_SERVERS", None)
    launch = {}
    if os.name == "nt":
        startup = subprocess.STARTUPINFO()
        startup.dwFlags |= subprocess.STARTF_USESHOWWINDOW
        startup.wShowWindow = subprocess.SW_HIDE
        launch.update(creationflags=subprocess.CREATE_NEW_CONSOLE, startupinfo=startup)
    entry = ["dotnet", exe] if exe.suffix == ".dll" else [exe]
    log = folder / "terminal.txt"
    try:
        with log.open("wb") as output, subprocess.Popen([*entry, "dsh-pane", session], cwd=folder,
                env=env, stdin=subprocess.PIPE, stdout=output, stderr=output, **launch) as pane:
            offset = 0
            def expect(marker, timeout=12):
                nonlocal offset
                end = time.monotonic() + timeout
                while time.monotonic() < end:
                    data = log.read_text(encoding="utf-8", errors="replace")
                    index = data.find(marker, offset)
                    if index >= 0:
                        offset = index + len(marker)
                        return
                    if pane.poll() is not None: break
                    time.sleep(.04)
                raise AssertionError((marker, data[-1800:]))
            def enter(line):
                pane.stdin.write((line+"\n").encode())
                pane.stdin.flush()
            idle = "\x1b[1mdsh >"
            try:
                expect("模型 PRO"); expect("思考 high"); expect(idle)
                enter("/model flash"); expect("✓ FLASH"); expect(idle)
                with closing(sqlite3.connect(root/"workbench.sqlite")) as db:
                    assert db.execute("SELECT session_model,model FROM windows WHERE session=?",(session,)).fetchone() == ("FLASH","flash")
                enter("/thought on"); expect("思考显示 on"); expect(idle)
                enter("test permission")
                expect("思考过程"); expect("first"); expect("second")
                expect("DeepSeek 等待审批 · fixture tool"); enter("y")
                expect("调用 1 次工具"); expect("decision=once"); expect("84"); expect(idle)
                enter("/thought compact"); expect("思考显示 compact"); expect(idle)
                enter("test cancel"); expect("DeepSeek 等待审批")
                interrupt(pane); expect("CANCEL_RECEIVED"); expect(idle)
                enter("run until cancel"); expect("WAITING_FOR_CANCEL")
                interrupt(pane); expect("CANCEL_RECEIVED"); expect(idle)
                enter("/approval auto"); expect("审批 自动"); expect(idle)
                enter("/thought off"); expect("思考显示 off"); expect(idle)
                enter("test automatic"); expect("decision="); expect(idle)
                enter("/trace"); expect("执行详情"); expect("[自动审批]"); expect(idle)
                enter("/usage"); expect("本次 4 轮 · 工具调用 3 次"); expect(idle)
                interrupt(pane); expect("再按一次 Ctrl+C"); assert pane.poll() is None
                enter("/exit"); assert pane.wait(timeout=10)==0
                text = log.read_text(encoding="utf-8")
                assert "\x1b[?1049h" not in text and "private-fixture-key" not in text
            finally:
                if pane.poll() is None:
                    if os.name=="nt":
                        subprocess.run(["taskkill","/pid",str(pane.pid),"/t","/f"],capture_output=True,timeout=10)
                    else: pane.kill()
    finally:
        server.shutdown(); server.server_close()
    print("PASS dsh-pane: startup options, thought modes, tool timing, manual/automatic approval, usage, real Ctrl+C at permission and idle, graceful exit")


if __name__=="__main__":
    exe=Path(sys.argv[1]).resolve()
    with tempfile.TemporaryDirectory(prefix="tui-",dir=exe.parent) as tmp:
        verify(exe,Path(tmp))
