"""Run the platform-terminal entry point against protocol fixtures without vendor accounts."""
from concurrent.futures import ThreadPoolExecutor
from http.server import ThreadingHTTPServer
from pathlib import Path
import os
import subprocess
import tempfile
import time
import threading
import sys
from uuid import uuid4
from check_dsh_tui import NoInbox, interrupt

FIXTURE = r"""#!/usr/bin/env node
import readline from "node:readline";
import assert from "node:assert/strict";
import {crc32} from "node:zlib";
const engine=process.env.TEST_DRIVER, sid=process.env.TEST_SESSION;
const send=message=>console.log(JSON.stringify(message));
const reply=(id,result)=>send({id,result});
const notice=(method,params)=>send({method,params});
let seq=0,turns=0;
const autopilot="https://agentclientprotocol.com/protocol/session-modes#autopilot";
let mode="agent",allowAll="off",approvalPolicy=null;
let collaborationPrompt;
const permissionChecks=[
 {command:["FF.AgentCollaboration","agent","receive-message"],allow:true},
 {command:["FF.AgentCollaboration","agent","report-task-status","--messageId","12345678","--status","working"],allow:true},
 {command:["FF.AgentCollaboration","agent","read-development-skill","--kind","develop"],allow:true},
 {command:["FF.AgentCollaboration","agent","kb-search","--query","test"],allow:true},
 {command:["FF.AgentCollaboration","agent","kb-read","--path","docs/example.md"],allow:true},
 {command:["FF.AgentCollaboration","agent","workbench-update","--action","restart"],allow:false},
 {command:["other-tool","agent","receive-message"],allow:false},
 {command:["FF.AgentCollaboration","agent","receive-message"],allow:false,explicit:true},
];
function checkPermission(index){
 const {command,explicit}=permissionChecks[index];
 send({id:9100+index,method:"session/request_permission",params:{sessionId:sid,requiresExplicitConsent:explicit,
   options:[{kind:"allow_once",optionId:"once"}],toolCall:{title:"structured CLI fixture",rawInput:{command}}}});
}
const copilotOptions=()=>({configOptions:[
 {id:"mode",currentValue:mode,options:[{value:"agent"},{value:autopilot}]},
 {id:"allow_all",currentValue:allowAll,options:[{value:"on"},{value:"off"}]}
]});
function frame(payload){
 const from=seq;seq++;
 const topic="conversation/"+sid, subscriptionId="subscription";
 const logical={topic,subscriptionId,logEpoch:"test",fromSeq:from,toSeq:seq,payload};
 const wire={topic,subscriptionId,wireVersion:3,logicalFrameOrdinal:seq,logicalFrameId:String(seq)};
 if(seq===1){
   const bytes=Buffer.from(JSON.stringify(logical)),mid=Math.floor(bytes.length/2);
   for(const index of [1,0]) notice("v4/conversation/frame",{frame:{...wire,kind:"fragment",deliveryKind:"initial",
     fragmentCount:2,fragmentIndex:index,logicalBytes:bytes.length,checksum:{algorithm:"crc32",value:crc32(bytes).toString(16).padStart(8,"0")},
     dataBase64:(index?bytes.subarray(mid):bytes.subarray(0,mid)).toString("base64")}});
 }else notice("v4/conversation/frame",{frame:{...wire,kind:"complete",deliveryKind:"online",frame:logical}});
}
for await(const line of readline.createInterface({input:process.stdin})){
 const {id,method,params:p,result}=JSON.parse(line);
 if(engine==="codex" || engine==="traecli"){
   assert.equal(process.argv[2],"app-server");
   if(method==="initialize")reply(id,{userAgent:"fixture"});
   if(method==="model/list")reply(id,{data:[{id:"model-one",displayName:"Model one",supportedReasoningEfforts:[]}]});
   if(method==="thread/resume"){assert.equal(p.threadId,sid);approvalPolicy=p.approvalPolicy??approvalPolicy;reply(id,{thread:{id:sid},model:"model-one"});}
   if(method==="turn/start"){
     assert.equal(p.threadId,sid);
     if(++turns===2){
       reply(id,{turn:{id:"cancel-turn"}});
       notice("item/agentMessage/delta",{threadId:sid,turnId:"cancel-turn",delta:"CANCEL_TARGET_READY"});
       continue;
     }
     if(turns===3){
       reply(id,{turn:{id:"after-cancel"}});
       notice("item/agentMessage/delta",{threadId:sid,turnId:"after-cancel",delta:"CONTINUED_AFTER_CANCEL"});
       notice("turn/completed",{threadId:sid,turn:{id:"after-cancel",status:"completed"}});
       continue;
     }
     assert.equal(turns,1);
     reply(id,{turn:{id:"turn"}});
     notice("turn/started",{threadId:sid,turn:{id:"turn"}});
     send({id:9001,method:"item/commandExecution/requestApproval",params:{threadId:sid,turnId:"other",command:"wrong turn"}});
     send({id:9002,method:"item/commandExecution/requestApproval",params:{threadId:sid,turnId:"turn",command:"fixture command"}});
   }
   if(method==="turn/interrupt"){
     assert.equal(p.threadId,sid);assert.equal(p.turnId,"cancel-turn");reply(id,{});
     notice("turn/completed",{threadId:sid,turn:{id:"cancel-turn",status:"interrupted"}});
   }
   if(!method && id===9001) assert.equal(result.decision,"decline");
   if(!method && id===9002){
     assert.equal(result.decision,approvalPolicy==="never"?"accept":"decline");
     notice("item/agentMessage/delta",{threadId:sid,turnId:"turn",delta:"CONFIRMED_FIXTURE_OUTPUT"});
     notice("turn/completed",{threadId:sid,turn:{id:"turn",status:"completed"}});
   }
 }else if(engine==="zcode"){
   assert.deepEqual(process.argv.slice(2,4),["app-server","--stdio"]);
   if(method==="runtime/capabilities")reply(id,{});
   if(method==="v4/conversation/subscribe"){
     assert.equal(p.topic,"conversation/"+sid);reply(id,{subscriptionId:"subscription"});
     frame({kind:"snapshot",snapshot:{sessionId:sid,seq:1,revision:1,logEpoch:"test",rows:{window:[]}}});
   }
   if(method==="v4/command"){
     assert.equal(p.type,"sendText");assert.equal(p.sessionId,sid);assert.equal(++turns,1);
     reply(id,{status:"accepted",result:{type:"inputAccepted"}});
     const row={rowId:1,turnId:"turn",kind:"turnHeader",sourceCommandId:p.commandId};
     frame({kind:"deltas",deltas:[
       {op:"row.appended",row:{...row,state:"running"}},
       {op:"row.appended",row:{rowId:2,turnId:"turn",kind:"assistantText",text:"CONFIRMED_FIXTURE_OUTPUT"}},
       {op:"row.upserted",row:{...row,state:"completedSuccess"}}
     ]});
   }
 }else{
   if(method==="initialize"){
     assert.ok(process.argv.includes(["opencode","antigravity"].includes(engine)?"acp":"--acp"));
     reply(id,{protocolVersion:1,agentCapabilities:{loadSession:true}});
   }
   if(method==="session/load"){
     assert.equal(p.sessionId,sid);assert.ok(Array.isArray(p.mcpServers));
     const target=process.env.FF_TEST_MODE;
     if(target && !process.env.TEST_NO_MODE && engine==="qoder")
       reply(id,{modes:{currentModeId:mode,availableModes:[{id:target}]}});
     else if(target && !process.env.TEST_NO_MODE)
       reply(id,{configOptions:[{id:"session_mode",category:"mode",currentValue:mode,options:[{value:target}]}]});
     else reply(id,engine==="copilot" && !process.env.TEST_OLD_COPILOT ? copilotOptions() : {configOptions:[]});
   }
   if(method==="session/set_mode"){
     assert.equal(engine,"qoder");assert.equal(p.sessionId,sid);assert.equal(p.modeId,process.env.FF_TEST_MODE);
     mode=p.modeId;reply(id,{});
   }
   if(method==="session/set_config_option"){
     if(process.env.FF_TEST_MODE){
       assert.equal(p.sessionId,sid);assert.equal(p.configId,"session_mode");assert.equal(p.value,process.env.FF_TEST_MODE);
       mode=p.value;reply(id,{configOptions:[{id:p.configId,currentValue:mode}]});continue;
     }
     assert.equal(engine,"copilot");assert.equal(p.sessionId,sid);
     if(p.configId==="mode"){assert.equal(p.value,autopilot);mode=p.value;allowAll="on";}
     else {assert.equal(p.configId,"allow_all");assert.equal(p.value,"off");allowAll="off";}
     reply(id,copilotOptions());
   }
   if(method==="session/prompt"){
     assert.equal(p.sessionId,sid);assert.equal(++turns,1);
     if(engine==="copilot"){assert.equal(mode,autopilot);assert.equal(allowAll,"off");}
     if(process.env.FF_TEST_MODE)assert.equal(mode,process.env.FF_TEST_MODE);
     if(process.env.TEST_CLI_PERMISSIONS){
       collaborationPrompt=id;
       checkPermission(0);
       continue;
     }
     notice("session/update",{sessionId:sid,update:{sessionUpdate:"agent_message_chunk",content:{text:"CONFIRMED_FIXTURE_OUTPUT"}}});
     reply(id,{stopReason:"end_turn"});
   }
   if(!method && id>=9100 && id<9100+permissionChecks.length){
     const index=id-9100, expected=permissionChecks[index].allow && !process.env.TEST_CLI_SHADOW;
     assert.equal(result.outcome.outcome,expected?"selected":"cancelled",JSON.stringify(permissionChecks[index]));
     if(index+1<permissionChecks.length) checkPermission(index+1);
     else {
       notice("session/update",{sessionId:sid,update:{sessionUpdate:"agent_message_chunk",content:{type:"text",text:"CLI_PERMISSION_FIXTURE_OK"}}});
       reply(collaborationPrompt,{stopReason:"end_turn"});
     }
   }
   if(method==="session/close"){reply(id,{});break;}
 }
}
"""

def verify(dll, case, port, engine):
    folder=case/engine
    folder.mkdir()
    script=folder/"fixture.mjs"
    script.write_text(FIXTURE,encoding="utf-8")
    launcher=script
    if os.name=="nt":
        launcher=folder/"fixture.cmd"
        launcher.write_text('@echo off\nnode "%~dp0fixture.mjs" %*\n')
    else:
        script.chmod(0o700)
    session="ses_"+uuid4().hex if engine=="opencode" else str(uuid4())
    env=dict(os.environ,TEST_DRIVER=engine,TEST_SESSION=session,FF_P0_WINDOW_GRANT="fixture",
             FF_AGENT_PORT=str(port),FF_DSH_WORKBENCH_ROOT="", FF_DSH_MCP_SERVERS="[]",
             FF_DSH_MODEL="", FF_DSH_EFFORT="", FF_PLATFORM_RPC_ARGS="[]")
    env.pop("FF_PLATFORM_CONTROL",None)
    env["FF_"+engine.upper()+"_EXE"]=str(launcher)
    if engine=="copilot":
        env["FF_PLATFORM_COPILOT_MODE"]="autopilot"
    explicit={"qwen":"auto-edit","qoder":"plan","antigravity":"plan","codebuddy":"acceptEdits"}.get(engine)
    if explicit:
        env["FF_TEST_MODE"]=env["FF_PLATFORM_ACP_MODE"]=explicit
    entry=["dotnet",dll,"platform-terminal",engine,session]
    if engine in ("codex","traecli"):
        launch={}
        if os.name=="nt":
            startup=subprocess.STARTUPINFO()
            startup.dwFlags |= subprocess.STARTF_USESHOWWINDOW
            startup.wShowWindow=subprocess.SW_HIDE
            launch.update(creationflags=subprocess.CREATE_NEW_CONSOLE,startupinfo=startup)
        log=folder/"rpc-terminal.log"
        with log.open("wb") as output, subprocess.Popen(entry,cwd=folder,env=env,stdin=subprocess.PIPE,
                stdout=output,stderr=output,**launch) as pane:
            try:
                automatic = engine == "codex"
                pane.stdin.write(b"/approval auto\nhello\nfollow-up\n" if automatic else b"hello\nn\nfollow-up\n")
                pane.stdin.flush()
                deadline=time.monotonic()+18
                while b"CANCEL_TARGET_READY" not in log.read_bytes():
                    assert pane.poll() is None and time.monotonic()<deadline, log.read_bytes()[-700:]
                    time.sleep(.05)
                interrupt(pane)
                pane.stdin.write(b"continue\n/exit\n");pane.stdin.flush()
                assert pane.wait(timeout=15)==0
                record=log.read_bytes()
                assert (b"[\xe8\x87\xaa\xe5\x8a\xa8\xe5\xae\xa1\xe6\x89\xb9]" in record)==automatic, record[-900:]
                for marker in (b"CONFIRMED_FIXTURE_OUTPUT",b"CANCEL_TARGET_READY",b"CONTINUED_AFTER_CANCEL"):
                    assert record.count(marker)==1,record[-700:]
            finally:
                if pane.poll() is None: pane.kill()
    else:
        result=subprocess.run(entry,cwd=folder,env=env,input="hello\n/exit\n",
                              text=True,encoding="utf-8",capture_output=True,timeout=25)
        assert result.returncode==0 and result.stdout.count("CONFIRMED_FIXTURE_OUTPUT")==1,(engine,result.stderr[-400:],result.stdout[-400:])
        if engine=="copilot":
            old=subprocess.run(entry,cwd=folder,env={**env,"TEST_OLD_COPILOT":"1"},input="hello\n",
                               text=True,encoding="utf-8",capture_output=True,timeout=25)
            assert old.returncode==76 and "CONFIRMED_FIXTURE_OUTPUT" not in old.stdout,old.returncode
        if explicit:
            old=subprocess.run(entry,cwd=folder,env={**env,"TEST_NO_MODE":"1"},input="hello\n",
                               text=True,encoding="utf-8",capture_output=True,timeout=25)
            assert old.returncode==76 and "CONFIRMED_FIXTURE_OUTPUT" not in old.stdout,old.returncode
        if engine=="qwen":
            trusted={**env,"TEST_CLI_PERMISSIONS":"1","PATH":str(dll.parent)+os.pathsep+env["PATH"]}
            for denied_count,extra in ((3,{}),(8,{"TEST_CLI_SHADOW":"1"})):
                if extra and os.name=="nt":
                    (folder/"FF.AgentCollaboration.exe").touch()
                elif extra:
                    shadow=folder/"FF.AgentCollaboration"
                    shadow.touch()
                    shadow.chmod(0o700)
                    extra["PATH"]=str(folder)+os.pathsep+trusted["PATH"]
                result=subprocess.run(entry,cwd=folder,env={**trusted,**extra},input="hello\n"+"n\n"*denied_count+"/exit\n",
                                      text=True,encoding="utf-8",capture_output=True,timeout=25)
                assert result.returncode==0 and "CLI_PERMISSION_FIXTURE_OK" in result.stdout, result.stdout[-1000:]
                assert result.stdout.count("[自动审批]")==8-denied_count, result.stdout[-1000:]
    return engine

if __name__=="__main__":
    dll=Path(sys.argv[1]).resolve()
    engines=["copilot","antigravity","opencode","qwen","codebuddy","qoder","codex","traecli","zcode"]
    with tempfile.TemporaryDirectory(prefix="ff-driver-contracts-") as tmp,ThreadingHTTPServer(("127.0.0.1",0),NoInbox) as http:
        threading.Thread(target=http.serve_forever,daemon=True).start()
        try:
            with ThreadPoolExecutor(max_workers=3) as pool:
                print("PASS",", ".join(pool.map(lambda engine:verify(dll,Path(tmp),http.server_port,engine),engines)))
        finally:
            http.shutdown()
