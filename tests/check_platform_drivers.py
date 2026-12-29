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
import sqlite3
from contextlib import closing
from unittest.mock import patch
from uuid import uuid4
from check_dsh_tui import NoInbox, interrupt
from check_workbench import host, http

FIXTURE = r"""#!/usr/bin/env node
import readline from "node:readline";
import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import {crc32} from "node:zlib";
const engine=process.env.TEST_DRIVER, sid=process.env.TEST_SESSION;
const receipts=process.env.TEST_RPC_RECEIPTS;
const steering=process.env.TEST_PLATFORM_STEER;
const lateSteer=process.env.TEST_LATE_CODEX_STEER==="1";
const batchProof=process.env.TEST_BATCH_PROOF;
const errors=process.env.TEST_PROTOCOL_ERRORS;
const archive=process.env.TEST_ARCHIVE_CASE;
let resumes=0;
const providerError={code:429,message:"Provider cannot complete this request.\nAvailable again at 23:47 UTC+8. Choose another model.\nAuthorization: Bearer fake-wire-secret"};
const send=message=>console.log(JSON.stringify(message));
const reply=(id,result)=>send({id,result});
const notice=(method,params)=>send({method,params});
let seq=0,turns=0,initialCommand,steerCommand;
const autopilot="https://agentclientprotocol.com/protocol/session-modes#autopilot";
let mode="agent",allowAll="off",approvalPolicy=null;
const testRoutes=process.env.TEST_QWEN_ROUTES==="1";
const oldRoute="qwen-route:v1:local-default", planRoute="qwen-route:v1:plan";
let currentRoute=oldRoute;
const qwenRoutes=()=>({
 configOptions:[{id:"model",currentValue:currentRoute,options:[
  {value:oldRoute,name:"Local default"}, {value:planRoute,name:"[ModelStudio Coding Plan] qwen3.5-plus"}
 ]}],
 models:{currentModelId:currentRoute,availableModels:[{modelId:planRoute,_meta:{baseModelId:"qwen3.5-plus"}}]}
});
let collaborationPrompt;
const permissionChecks=[
 {command:["FF.AgentCollaboration","agent","receive-message"],allow:true},
 {command:["FF.AgentCollaboration","agent","report-task-status","--messageId","12345678","--status","working"],allow:true},
 {command:["FF.AgentCollaboration","agent","read-development-skill","--kind","develop"],allow:true},
 {command:["FF.AgentCollaboration","agent","read-collaboration-skill","--topic","messaging"],allow:true},
 {command:["FF.AgentCollaboration","agent","read-development-skill","--kind","review","--topic","review-checklist"],allow:true},
 {command:["FF.AgentCollaboration","agent","read-collaboration-skill","--topic","../SKILL.md"],allow:false},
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
async function holdFirstFrame(accept, kind="ack") {
 fs.writeFileSync(path.join(receipts,kind+".time"),String(Date.now()));
 accept();
 while(!fs.existsSync(path.join(receipts,kind+".release"))) {
   await new Promise(resolve=>setTimeout(resolve,10));
 }
}
for await(const line of readline.createInterface({input:process.stdin})){
 const {id,method,params:p,result}=JSON.parse(line);
 if(engine==="codex" || engine==="traecli"){
   assert.equal(process.argv[2],"app-server");
   if(method==="initialize")reply(id,{userAgent:"fixture"});
   if(method==="model/list")reply(id,{data:[{id:"model-one",displayName:"Model one",supportedReasoningEfforts:[]}]});
   if(archive && method.startsWith("thread/")){
     fs.appendFileSync("archive.log",JSON.stringify([method,p])+"\n");
     if(method==="thread/unarchive"){
       assert.deepEqual(p,{threadId:sid});
       if(archive==="denied")send({id,error:{code:-32001,message:"unarchive denied"}});
       else reply(id,{thread:{id:sid}});
       continue;
     }
   }
   if(method==="thread/resume"){
     assert.equal(p.threadId,sid);approvalPolicy=p.approvalPolicy??approvalPolicy;
     if(archive && (++resumes===1 || archive==="again")){
       const message=archive==="invalid"?"invalid thread parameter":
         "session "+sid+" is archived. "+(resumes>1?"retry failed":"Run 'codex unarchive "+sid+"' first.");
       send({id,error:{code:archive==="wrong-code"?-32602:-32600,message}});
       continue;
     }
     if(errors==="startup"){send({id,error:providerError});continue;}
     reply(id,{thread:{id:sid,turns:[{items:[
       {type:"userMessage",content:[{type:"text",text:"FIXTURE_PREVIOUS_QUESTION"}]},
       {type:"agentMessage",text:"FIXTURE_PREVIOUS_ANSWER"}
     ]}]},model:"model-one"});
   }
   if(method==="turn/start"){
     assert.equal(p.threadId,sid);
     if(process.env.TEST_MCP_ASK){
       reply(id,{turn:{id:"consent"}});
       send({id:9010,method:"mcpServer/elicitation/request",params:{
         threadId:sid,turnId:"consent",serverName:"fixture",mode:"form",
         requestedSchema:{type:"object",properties:{}},message:"MCP_CONFIRM_FIXTURE"}});
       continue;
     }
     if(batchProof) fs.appendFileSync(batchProof,JSON.stringify([method,p.input[0].text])+"\n");
     if(errors) {
       const text=p.input[0].text;
       if(text.includes("failure-before-ack")) {send({id,error:providerError});continue;}
       reply(id,{turn:{id:"test-turn"}});
       if(text.includes("no-error-detail")) {
         notice("turn/completed",{threadId:sid,turn:{id:"test-turn",status:"failed"}});
         continue;
       }
       if(text.includes("failure-after-ack")) {
         notice("item/agentMessage/delta",{threadId:sid,turnId:"test-turn",delta:"PARTIAL_OUTPUT"});
         notice("error",{threadId:sid,turnId:"test-turn",willRetry:false,error:providerError});
         notice("turn/completed",{threadId:sid,turn:{id:"test-turn",status:"failed",error:providerError}});
       }else{
         notice("error",{threadId:sid,turnId:"another-turn",willRetry:false,error:{message:"FOREIGN_TURN_ERROR"}});
         notice("error",{threadId:sid,turnId:"test-turn",willRetry:true,error:{code:503,message:"Temporary upstream error"}});
         while(!fs.existsSync(errors+".release")) await new Promise(resolve=>setTimeout(resolve,20));
         notice("item/agentMessage/delta",{threadId:sid,turnId:"test-turn",delta:"Recovered response quoting HTTP 429"});
         notice("turn/completed",{threadId:sid,turn:{id:"test-turn",status:"completed"}});
       }
       continue;
     }
     if(steering){
       assert.equal(++turns,1,"a follow-up must use turn/steer");
       fs.writeFileSync(steering+".starting","turn/start");
       while(!fs.existsSync(steering+".release")) await new Promise(resolve=>setTimeout(resolve,10));
       reply(id,{turn:{id:"steering-turn"}});
       continue;
     }
     if(receipts){
       if(p.input[0].text.includes("reject-before-ack")){
         send({id,error:{code:-32000,message:"fixture rejected"}});
       }else{
         await holdFirstFrame(()=>reply(id,{turn:{id:"receipt-turn"}}));
         notice("item/agentMessage/delta",{threadId:sid,turnId:"receipt-turn",delta:"FIRST_MODEL_FRAME"});
         notice("turn/completed",{threadId:sid,turn:{id:"receipt-turn",status:"completed"}});
       }
       continue;
     }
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
   if(method==="turn/steer"){
     assert(steering);assert.equal(p.threadId,sid);assert.equal(p.expectedTurnId,"steering-turn");
     if(batchProof) fs.appendFileSync(batchProof,JSON.stringify([method,p.input[0].text])+"\n");
     const followup=p.input[0].text.match(/steer-follow-up(?:-early)?/)?.[0];
     assert(followup);
     fs.appendFileSync(steering,followup+"\n");
     if(lateSteer){
       notice("turn/completed",{threadId:sid,turn:{id:"steering-turn",status:"completed"}});
       await new Promise(resolve=>setTimeout(resolve,150));
     }
     reply(id,{turnId:"steering-turn"});
     continue;
   }
   if(method==="turn/interrupt"){
     if(steering) fs.writeFileSync(steering+".interrupted","turn/interrupt");
     assert.equal(p.threadId,sid);assert.equal(p.turnId,"cancel-turn");reply(id,{});
     notice("turn/completed",{threadId:sid,turn:{id:"cancel-turn",status:"interrupted"}});
   }
   if(!method && id===9010){
     assert.equal(result.action,process.env.TEST_MCP_ASK);
     if(result.action==="accept")assert.deepEqual(result.content,{});
     notice("item/agentMessage/delta",{threadId:sid,turnId:"consent",delta:"MCP_DECISION_"+result.action});
     notice("turn/completed",{threadId:sid,turn:{id:"consent",status:"completed"}});
   }
   if(!method && id===9001) assert.equal(result.decision,"decline");
   if(!method && id===9002){
     if (engine==="codex") assert.equal(approvalPolicy,"on-request");
     assert.equal(result.decision,"decline");
     notice("item/agentMessage/delta",{threadId:sid,turnId:"turn",delta:"CONFIRMED_FIXTURE_OUTPUT"});
     notice("turn/completed",{threadId:sid,turn:{id:"turn",status:"completed"}});
   }
 }else if(engine==="zcode"){
   assert.deepEqual(process.argv.slice(2,4),["app-server","--stdio"]);
   if(method==="runtime/capabilities")reply(id,{});
   if(method==="v4/conversation/subscribe"){
     assert.equal(p.topic,"conversation/"+sid);reply(id,{subscriptionId:"subscription"});
     frame({kind:"snapshot",snapshot:{sessionId:sid,seq:1,revision:1,logEpoch:"test",rows:{window:[
       {rowId:1,turnId:"previous",kind:"userText",text:"FIXTURE_PREVIOUS_QUESTION"},
       {rowId:2,turnId:"previous",kind:"assistantText",text:"FIXTURE_PREVIOUS_ANSWER"}
     ]}}});
   }
   if(method==="v4/command"){
     if(steering && p.type==="resolveInteraction"){
       assert.equal(p.sessionId,sid);
       assert.equal(p.payload.interactionId,"steer-permission");
       assert.equal(p.payload.answer.optionId,"allow-steer-once");
       fs.writeFileSync(steering+".permission-ack","allow-steer-once");
       reply(id,{status:"accepted"});
       frame({kind:"deltas",deltas:[
         {op:"state.updated",patch:{pendingInteractions:[]}},
         {op:"row.upserted",row:{rowId:3,turnId:"active",kind:"turnHeader",state:"completedSuccess",sourceCommandId:initialCommand}},
         {op:"row.upserted",row:{rowId:4,turnId:"steer-turn",kind:"turnHeader",state:"completedSuccess",sourceCommandId:steerCommand}}
       ]});
       continue;
     }
     assert.equal(p.type,"sendText");assert.equal(p.sessionId,sid);
     if(errors && p.payload.text.includes("failure-before-ack")) {reply(id,{status:"rejected",error:providerError});continue;}
     if(steering){
       if(!initialCommand){
         initialCommand=p.commandId;
         reply(id,{status:"accepted"});
         frame({kind:"deltas",deltas:[{op:"row.appended",row:{rowId:3,turnId:"active",kind:"turnHeader",state:"running",sourceCommandId:initialCommand}}]});
       }else{
         assert.notEqual(p.commandId,initialCommand);
         assert.match(p.payload.text,/steer-follow-up/);
         steerCommand=p.commandId;
         fs.writeFileSync(steering,"accepted");
         reply(id,{status:"accepted"});
         while(!fs.existsSync(steering+".request-permission")) await new Promise(resolve=>setTimeout(resolve,10));
         const tool={toolName:"ZCode steer approval",options:[
           {kind:"allowOnce",optionId:"allow-steer-once"},{kind:"deny",optionId:"deny-steer"}
         ]};
         frame({kind:"deltas",deltas:[
           {op:"row.appended",row:{rowId:4,turnId:"steer-turn",kind:"turnHeader",state:"running",sourceCommandId:steerCommand}},
           {op:"state.updated",patch:{pendingInteractions:[
             {kind:"permission",turnId:"unrelated-turn",interactionId:"unrelated-permission",payload:tool},
             {kind:"permission",turnId:"steer-turn",interactionId:"steer-permission",payload:tool}
           ]}}
         ]});
       }
       continue;
     }
     if(receipts && p.payload.text.includes("reject-before-ack")) { reply(id,{status:"rejected"});continue; }
     if(!errors) assert.equal(++turns,1);
     const accept=()=>reply(id,{status:"accepted",result:{type:"inputAccepted"}});
     if(receipts) await holdFirstFrame(accept);
     else accept();
     const row={rowId:1,turnId:"turn",kind:"turnHeader",sourceCommandId:p.commandId};
     frame({kind:"deltas",deltas:[
       {op:"row.appended",row:{...row,state:"running"}},
       {op:"row.appended",row:{rowId:2,turnId:"turn",kind:"assistantText",text:errors?"PARTIAL_OUTPUT":"CONFIRMED_FIXTURE_OUTPUT"}},
       {op:"row.upserted",row:errors?{...row,state:"failed",error:providerError}:{...row,state:"completedSuccess"}}
     ]});
   }
 }else{
   if(method==="initialize"){
     if(engine!=="dsh") assert.ok(process.argv.includes(["opencode","antigravity"].includes(engine)?"acp":"--acp"));
     if(engine==="copilot")
       assert.deepEqual(process.argv.filter(arg=>arg.startsWith("--allow-")),["--allow-tool=ff_collab(request_user_confirmation)"]);
     if(engine==="codebuddy")
       assert.deepEqual(process.argv.slice(2),["--acp","--allowedTools","mcp__ff_collab__request_user_confirmation"]);
     if(errors) assert.deepEqual(p.clientCapabilities.session.notices,{});
     reply(id,{protocolVersion:1,agentCapabilities:{loadSession:true,sessionCapabilities:{resume:{}}}});
   }
   if(method==="session/load" || engine==="dsh" && method==="session/resume"){
     assert.equal(p.sessionId,sid);assert.ok(Array.isArray(p.mcpServers));
     if(errors==="startup"){send({id,error:providerError});continue;}
     if(testRoutes) {reply(id,qwenRoutes());continue;}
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
     if(testRoutes) {
       assert.equal(p.configId,"model");assert.equal(p.value,planRoute);
       currentRoute=planRoute;reply(id,qwenRoutes());continue;
     }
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
     assert.equal(p.sessionId,sid);
     if(errors){
       if(p.prompt[0].text.includes("failure-after-ack")){
         notice("session/update",{sessionId:sid,update:{sessionUpdate:"notice",severity:"error",title:"Connection warning",description:"The provider will continue."}});
         notice("session/update",{sessionId:sid,update:{sessionUpdate:"agent_message_chunk",content:{text:"PARTIAL_OUTPUT"}}});
       }
       send({id,error:providerError});
       continue;
     }
     if(receipts){
       const text=p.prompt[0].text;
       fs.appendFileSync(path.join(receipts,"received-prompt.log"),JSON.stringify(text)+"\n");
       if(text.includes("reject-before-ack")) send({id,error:{code:-32000,message:"fixture rejected"}});
       else{
         const kind=text.includes("fixture-info-receipt")?"session_info_update":"user_message_chunk";
         await holdFirstFrame(()=>notice("session/update",{sessionId:sid,update:{sessionUpdate:kind,content:{text:"request accepted"}}}),kind);
         notice("session/update",{sessionId:sid,update:{sessionUpdate:"agent_message_chunk",content:{text:"FIRST_MODEL_FRAME"}}});
         reply(id,{stopReason:"end_turn"});
       }
       continue;
     }
     assert.equal(++turns,1);
     if(testRoutes) assert.equal(currentRoute,planRoute);
     if(engine==="copilot"){assert.equal(mode,autopilot);assert.equal(allowAll,"off");}
     if(process.env.FF_TEST_MODE)assert.equal(mode,process.env.FF_TEST_MODE);
     if(engine==="antigravity" && process.env.TEST_AGY_DECISION){
       collaborationPrompt=id;
       send({id:9150,method:"session/request_permission",params:{sessionId:sid,
         requiresExplicitConsent:process.env.TEST_AGY_EXPLICIT==="1",
         options:[{kind:"allow_once",optionId:"once"},{kind:"allow_always",optionId:"always"}],
         toolCall:{title:"ff_collab collab_read",rawInput:{command:"kb_search"}}}});
       continue;
     }
     if(process.env.TEST_CLI_PERMISSIONS){
       collaborationPrompt=id;
       checkPermission(0);
       continue;
     }
     notice("session/update",{sessionId:sid,update:{sessionUpdate:"agent_message_chunk",content:{text:"CONFIRMED_FIXTURE_OUTPUT"}}});
     reply(id,{stopReason:"end_turn"});
   }
   if(!method && id===9150 && process.env.TEST_AGY_DECISION){
     assert.equal(result.outcome.outcome,process.env.TEST_AGY_DECISION);
     if(result.outcome.outcome==="selected") assert.equal(result.outcome.optionId,"once");
     notice("session/update",{sessionId:sid,update:{sessionUpdate:"agent_message_chunk",
       content:{type:"text",text:"AGY_DECISION_"+result.outcome.outcome}}});
     reply(collaborationPrompt,{stopReason:"end_turn"});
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

def verify_archive(entry,folder,env,engine):
    import json
    resume="thread/resume"
    recover=[resume,"thread/unarchive"]
    cases=[("recover",recover+[resume],"FIXTURE_PREVIOUS_ANSWER"),
           ("invalid",[resume],"invalid thread parameter"),
           ("wrong-code",[resume],"is archived"),
           ("denied",recover,"unarchive denied"),
           ("again",recover+[resume],"retry failed")] if engine=="codex" else [
           ("trae",[resume],"is archived")]
    log=folder/"archive.log"
    for name,expected,marker in cases:
        log.write_text("",encoding="utf-8")
        run=subprocess.run(entry,cwd=folder,env={**env,"TEST_ARCHIVE_CASE":name},input="/exit\n",
                           text=True,encoding="utf-8",capture_output=True,timeout=30)
        calls=[json.loads(line) for line in log.read_text("utf-8").splitlines()]
        assert [method for method,_ in calls]==expected,(name,calls,run.stderr[-400:])
        assert (run.returncode==0)==(name=="recover") and marker in run.stdout+run.stderr,(name,run.stderr[-500:])
        if len(calls)==3: assert calls[0]==calls[2],calls
        print("PASS archive",engine,name,expected,flush=True)


def verify(dll, case, port, engine, archive_only=False, mcp_only=False):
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
    if mcp_only and engine=="antigravity":
        # A tool title cannot establish the identity of a trusted server.
        env.pop("FF_TEST_MODE")
        env["FF_PLATFORM_ACP_MODE"]=""
        for policy,consent,key,expect in [("ask",False,"n","cancelled"), ("ask",False,"y","selected"),
                                          ("auto",False,"","selected"), ("auto",True,"n","cancelled")]:
            settings=dict(env,FF_DSH_APPROVAL=policy,TEST_AGY_EXPLICIT=str(int(consent)),TEST_AGY_DECISION=expect)
            run=subprocess.run(entry,cwd=folder,env=settings,input="hello\n"+(key+"\n" if key else "")+"/exit\n",
                               capture_output=True,text=True,encoding="utf-8",timeout=30)
            assert run.returncode==0 and "AGY_DECISION_"+expect in run.stdout,(run.stdout[-700:],run.stderr[-250:])
            print("PASS Antigravity ACP",policy,"explicit" if consent else "ordinary",expect)
        return engine
    if mcp_only:
        for key,expected in [("y","accept"),("n","decline")]:
            run=subprocess.run(entry,cwd=folder,env={**env,"TEST_MCP_ASK":expected},
                input=f"/approval ask\nhello\n{key}\n/exit\n",capture_output=True,text=True,encoding="utf-8",timeout=30)
            assert run.returncode==0 and "MCP_CONFIRM_FIXTURE" in run.stdout and "MCP_DECISION_"+expected in run.stdout,(run.stdout[-700:],run.stderr[-250:])
            print("PASS Codex MCP ask",expected)
        return engine
    if engine in ("codex","traecli"):
        verify_archive(entry,folder,env,engine)
        if archive_only:
            return engine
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
                pane.stdin.write(b"/approval auto\nhello\nn\n/trace\nfollow-up\n" if automatic else b"hello\nn\nfollow-up\n")
                pane.stdin.flush()
                deadline=time.monotonic()+18
                while b"CANCEL_TARGET_READY" not in log.read_bytes():
                    assert pane.poll() is None and time.monotonic()<deadline, log.read_bytes()[-700:]
                    time.sleep(.05)
                interrupt(pane)
                pane.stdin.write(b"continue\n/exit\n");pane.stdin.flush()
                assert pane.wait(timeout=15)==0
                record=log.read_bytes()
                assert (b"[\xe8\x87\xaa\xe5\x8a\xa8\xe5\xae\xa1\xe6\x89\xb9]" in record)==False, record[-900:]
                for marker in (b"CONFIRMED_FIXTURE_OUTPUT",b"CANCEL_TARGET_READY",b"CONTINUED_AFTER_CANCEL"):
                    assert record.count(marker)==1,record[-700:]
                for marker in ("FIXTURE_PREVIOUS_QUESTION","FIXTURE_PREVIOUS_ANSWER","以上为历史对话"):
                    assert record.count(marker.encode())==1,record[-1000:]
            finally:
                if pane.poll() is None: pane.kill()
    else:
        result=subprocess.run(entry,cwd=folder,env=env,input="hello\n/exit\n",
                              text=True,encoding="utf-8",capture_output=True,timeout=25)
        assert result.returncode==0 and result.stdout.count("CONFIRMED_FIXTURE_OUTPUT")==1,(engine,result.stderr[-400:],result.stdout[-400:])
        if engine=="zcode":
            for marker in ("FIXTURE_PREVIOUS_QUESTION","FIXTURE_PREVIOUS_ANSWER","以上为历史对话"):
                assert result.stdout.count(marker)==1, result.stdout[-1000:]
        if engine=="copilot":
            old=subprocess.run(entry,cwd=folder,env={**env,"TEST_OLD_COPILOT":"1"},input="hello\n",
                               text=True,encoding="utf-8",capture_output=True,timeout=25)
            assert old.returncode==76 and "CONFIRMED_FIXTURE_OUTPUT" not in old.stdout,old.returncode
        if explicit:
            old=subprocess.run(entry,cwd=folder,env={**env,"TEST_NO_MODE":"1"},input="hello\n",
                               text=True,encoding="utf-8",capture_output=True,timeout=25)
            assert old.returncode==76 and "CONFIRMED_FIXTURE_OUTPUT" not in old.stdout,old.returncode
        if engine=="qwen":
            for legacy in ("qwen3.5-plus","qwen3.5-plus(openai)"):
                route_env={**env,"TEST_QWEN_ROUTES":"1","FF_TEST_MODE":"","FF_PLATFORM_ACP_MODE":"","FF_DSH_MODEL":legacy}
                result=subprocess.run(entry,cwd=folder,env=route_env,input="hello\n/exit\n",
                                      text=True,encoding="utf-8",capture_output=True,timeout=25)
                assert result.returncode==0 and "CONFIRMED_FIXTURE_OUTPUT" in result.stdout, result.stderr
            trusted={**env,"TEST_CLI_PERMISSIONS":"1","PATH":str(dll.parent)+os.pathsep+env["PATH"]}
            for denied_count,extra in ((4,{}),(11,{"TEST_CLI_SHADOW":"1"})):
                if extra and os.name=="nt":
                    (folder/"FF.AgentCollaboration.exe").touch()
                elif extra:
                    shadow=folder/"FF.AgentCollaboration"
                    shadow.touch()
                    shadow.chmod(0o700)
                    extra["PATH"]=str(folder)+os.pathsep+trusted["PATH"]
                result=subprocess.run(entry,cwd=folder,env={**trusted,**extra},input="hello\n"+"n\n"*denied_count+"/trace\n/exit\n",
                                      text=True,encoding="utf-8",capture_output=True,timeout=25)
                assert result.returncode==0 and "CLI_PERMISSION_FIXTURE_OK" in result.stdout, result.stdout[-1000:]
                assert result.stdout.count("[自动审批]")==11-denied_count, result.stdout[-1000:]
    return engine


def verify_steer(executable,case,engine):
    case.mkdir()
    script=case/"fixture.mjs"
    script.write_text(FIXTURE,encoding="utf-8")
    launcher=script
    if os.name=="nt":
        launcher=case/"fixture.cmd"
        launcher.write_text('@echo off\nnode "%~dp0fixture.mjs" %*\n')
    else:
        launcher.chmod(0o700)
    session,wid=str(uuid4()),uuid4().hex
    proof=case/"steer-ack"
    state=case/"state"
    overrides={f"FF_{engine.upper()}_EXE":str(launcher),"TEST_DRIVER":engine,"TEST_SESSION":session,
               "TEST_PLATFORM_STEER":str(proof)}
    with patch.dict(os.environ,overrides), host(executable,state,case) as base, closing(sqlite3.connect(state/"workbench.sqlite")) as db:
        def api(route,body=None,method=None):
            status,data=http(base,"/api/"+route,body,method=method)
            assert status<300,(route,status,data)
            return data
        def until(check, failure="no protocol steer status or receipt"):
            deadline=time.monotonic()+15
            while time.monotonic()<deadline:
                if (found:=check()): return found
                time.sleep(.05)
            raise AssertionError(failure)
        def view():
            return next(row for row in api("state")["windows"] if row["agent"]["id"]==wid)
        topic=api("topics",{"name":engine+" steer","project":str(case)})["id"]
        db.execute("""INSERT INTO windows(id,name,engine,project,session,session_title,topic_id,receive_mode,auto_receive)
                      VALUES(?,?,?,?,?,'Steer',?,'queued',1)""",(wid,engine+" steer",engine,str(case),session,topic))
        db.commit()
        route="windows/"+wid
        api(route+"/start",{})
        until(lambda:view()["activity"]=="idle")
        assert view()["effectiveTerminalMode"]=="platform" and view()["agent"]["terminalMode"] is None
        api("topics/"+topic+"/chat",{"text":"start fixture turn","targets":[wid]})
        if engine in ("codex","traecli"):
            until(proof.with_suffix(".starting").is_file)
            assert view()["activity"]=="working" and not (view().get("platformStatus") or {}).get("canSteer"),view()
            api("topics/"+topic+"/chat",{"text":"steer-follow-up-early","targets":[wid]})
            until(lambda:db.execute("""SELECT 1 FROM inbox WHERE target=? AND text='steer-follow-up-early'
                                      AND native_offer='queued' AND state='pending'""",(wid,)).fetchone())
            # While the driver has no turn ID yet, eligibility must not be rewritten to priority (interrupt).
            time.sleep(1)
            assert db.execute("""SELECT state,native_offer FROM inbox WHERE target=? AND text='steer-follow-up-early'""",
                              (wid,)).fetchone()==("pending","queued")
            proof.with_suffix(".release").touch()
            until(lambda:db.execute("""SELECT 1 FROM inbox WHERE target=? AND text='steer-follow-up-early'
                                      AND state='delivered'""",(wid,)).fetchone())
        until(lambda:(view().get("platformStatus") or {}).get("canSteer"))
        api("topics/"+topic+"/chat",{"text":"steer-follow-up","targets":[wid]})
        until(lambda:db.execute("""SELECT 1 FROM inbox WHERE target=? AND text='steer-follow-up'
                                    AND state='delivered' AND delivered_by='steer'""",(wid,)).fetchone())
        marks="steer-follow-up-early\nsteer-follow-up\n" if engine in ("codex","traecli") else "accepted"
        until(lambda:proof.is_file() and proof.read_text()==marks,"fixture did not record the accepted follow-up")
        assert not proof.with_suffix(".interrupted").exists()
        assert view()["activity"]=="working",view()
        def appended():
            entries=api(route+"/platform-transcript")["entries"]
            return any(addition["text"]=="steer-follow-up" for entry in entries for addition in (entry.get("steeredInputs") or []))
        until(appended,"appended input was not published on the pane transcript")
        if engine=="zcode":
            proof.with_suffix(".request-permission").touch()
            prompt=until(lambda:(view().get("platformStatus") or {}).get("pendingApproval"),
                         "ZCode never surfaced the appended turn's approval")
            assert prompt["tool"]=="ZCode steer approval",prompt
            status,page=http(base,"/api/page",method="POST",**{"X-FF-Page":"open"})
            assert status==200,(status,page)
            decision={"terminal":view()["terminal"],"action":"permission","id":prompt["id"],"value":"y"}
            status,outcome=http(base,"/api/"+route+"/platform-control",decision,**{"X-FF-View":page})
            assert status==204,(status,outcome)
            acknowledged=proof.with_suffix(".permission-ack")
            until(acknowledged.is_file,"ZCode did not receive the appended turn's approval answer")
            assert acknowledged.read_text()=="allow-steer-once"
            until(lambda:view()["activity"]=="idle","ZCode did not complete both turns after approval")
            print("PASS ZCode: appended turn approval resolved; unrelated turn ignored")
        api(route+"/stop",{})
    print(f"PASS default platform {engine}: busy protocol ACK and delivered before model output")


def verify_codex_late_ack(executable,case):
    """Use the real platform host and durable inbox, independently of ConPTY."""
    from urllib.parse import urlencode, urlsplit
    from urllib.request import Request, urlopen
    from check_group_chat import agent
    import json

    case.mkdir()
    proof=case/"steer-ack"
    proof.with_suffix(".release").touch()
    (case/"fixture.mjs").write_text(FIXTURE,encoding="utf-8")
    launcher=case/"fixture.cmd"
    launcher.write_text('@echo off\nnode "%~dp0fixture.mjs" %*\n',encoding="ascii")
    sid=str(uuid4())
    root=case/"state"
    with host(executable,root,case) as base, closing(sqlite3.connect(root/"workbench.sqlite")) as db:
        status,topic=http(base,"/api/topics",{"project":str(case),"name":"Codex late acknowledgement"})
        assert status==200,topic
        wid,grant=agent(db,topic["id"],case,"Codex")
        db.execute("UPDATE windows SET active_terminal_mode='platform', terminal_mode='platform', session=? WHERE id=?",(sid,wid))
        db.commit()
        control="ff-test-steer-"+uuid4().hex
        env=dict(os.environ,FF_CODEX_EXE=str(launcher),FF_DSH_WORKBENCH_ROOT=str(root),FF_PLATFORM_CONTROL=control,
                 FF_AGENT_PORT=str(urlsplit(base).port),FF_P0_WINDOW_GRANT=grant,TEST_DRIVER="codex",
                 TEST_SESSION=sid,TEST_PLATFORM_STEER=str(proof),TEST_LATE_CODEX_STEER="1")
        for key in ("FF_PLATFORM_RPC_ARGS","FF_DSH_MODEL","FF_DSH_EFFORT","FF_DSH_MCP_SERVERS"):
            env.pop(key,None)
        entry=["dotnet",executable] if executable.suffix==".dll" else [executable]
        def until(check):
            deadline=time.monotonic()+12
            while time.monotonic()<deadline:
                if check(): return
                time.sleep(.05)
            raise AssertionError("Codex did not reach the expected test state")

        with (case/"terminal.log").open("w+b") as log, subprocess.Popen(
            [*entry,"platform-terminal","codex",sid],cwd=case,env=env,stdin=subprocess.PIPE,
            stdout=log,stderr=subprocess.STDOUT,text=True,encoding="utf-8",
        ) as pane:
            try:
                pane.stdin.write("Start the fixture turn\n")
                pane.stdin.flush()
                until(proof.with_suffix(".starting").is_file)
                message=uuid4().hex
                form=urlencode({"id":message,"text":"steer-follow-up"}).encode()
                with urlopen(Request(f"{base}/api/windows/{wid}/messages",data=form),timeout=5) as response:
                    assert json.load(response)["id"]==message
                db.execute("UPDATE inbox SET native_offer='manual' WHERE id=?",(message,))
                db.commit()
                with open("\\\\.\\pipe\\"+control,"r+b",buffering=0) as pipe:
                    pipe.write((json.dumps({"Action":"steer","Id":message})+"\n").encode())
                    reply=json.loads(pipe.readline())
                    assert reply["Ok"],reply
                assert db.execute("SELECT state FROM inbox WHERE id=?",(message,)).fetchone()==("delivered",)
                assert proof.read_text()=="steer-follow-up\n"
                print("PASS Codex: a steer acknowledgement after turn completion confirms delivery once")
            finally:
                pane.stdin.close()
                try: pane.wait(6)
                except subprocess.TimeoutExpired:
                    pane.terminate()


if __name__=="__main__":
    dll=Path(sys.argv[1]).resolve()
    engines=["copilot","antigravity","opencode","qwen","codebuddy","qoder","codex","traecli","zcode"]
    with tempfile.TemporaryDirectory(prefix="ff-driver-contracts-") as tmp,ThreadingHTTPServer(("127.0.0.1",0),NoInbox) as server:
        threading.Thread(target=server.serve_forever,daemon=True).start()
        try:
            if "--mcp-ask" in sys.argv:
                verify(dll,Path(tmp),server.server_port,"codex",mcp_only=True)
                verify(dll,Path(tmp),server.server_port,"antigravity",mcp_only=True)
                sys.exit(0)
            if "--archive" in sys.argv:
                for engine in ("codex","traecli"):
                    verify(dll,Path(tmp),server.server_port,engine,archive_only=True)
                sys.exit(0)
            with ThreadPoolExecutor(max_workers=3) as pool:
                print("PASS",", ".join(pool.map(lambda engine:verify(dll,Path(tmp),server.server_port,engine),engines)))
            if os.name=="nt": verify_codex_late_ack(dll,Path(tmp)/"codex-late-ack")
            for engine in ("codex","traecli","zcode"):
                verify_steer(dll,Path(tmp)/("steer-"+engine),engine)
        finally:
            server.shutdown()
