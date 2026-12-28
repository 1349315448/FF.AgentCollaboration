import test from "node:test";
import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
import ts from "typescript";

// Compile the same standalone adapters without mounting a DOM or starting a server.
function load(path,dependencies={}){
  const source=readFileSync(new URL("../src/"+path+".ts",import.meta.url),"utf8");
  const {outputText}=ts.transpileModule(source,{compilerOptions:{target:ts.ScriptTarget.ES2022,module:ts.ModuleKind.CommonJS}});
  const exports={};
  new Function("exports","require",outputText)(exports,key=>dependencies[key]);
  return exports;
}
const channel=load("store/channel");
const {command,fact}=channel;
const {bindInspector,openInspectorView,onInspectorOpened,mobileSurfaceCommand}=load("store/layoutActivity",{"./channel":channel});
const {insertInPane,pickPaneFiles,showPaneTerminal}=load("services/paneCommands");
const {startReplay,writeFrame,resumeFrames}=load("services/terminalReplay");

test("one receiver, explicit refusal, no fallback and stale owner cleanup",()=>{
  const endpoint=command();
  assert.equal(endpoint.request(),false);
  const received=[];
  const old=endpoint.bind(()=>assert.fail("obsolete"));
  const release=endpoint.bind(value=>{received.push(value);return value==="allowed";});
  old();
  assert.equal(endpoint.request("blocked"),false);
  assert.equal(endpoint.request("allowed"),true);
  release();
  assert.equal(endpoint.request("allowed"),false);
  assert.deepEqual(received,["blocked","allowed"]);
  assert.equal(mobileSurfaceCommand.request("chat"),false);
});

test("inspector publishes only accepted views, observers release independently",()=>{
  const events=[];
  const a=onInspectorOpened(kind=>events.push(kind));
  const b=onInspectorOpened(kind=>events.push("also "+kind));
  assert.equal(openInspectorView({kind:"file"}),false);
  const unbind=bindInspector(request=>request.topic!=="other");
  assert.equal(openInspectorView({kind:"document",topic:"other",id:"wrong"}),false);
  assert.equal(openInspectorView({kind:"file",project:"demo",path:"draft.md"}),true);
  a();
  assert.equal(openInspectorView({kind:"section",section:"changes"}),true);
  b();unbind();
  assert.deepEqual(events,["file","also file","also section"]);
});

test("aborting observers mid-publish skips stale listeners, no duplicate replay",()=>{
  const topic=fact(),life=new AbortController(),seen=[];
  const release=topic.subscribe(v=>{seen.push(v);life.abort();});
  topic.subscribe(()=>assert.fail("gone"),life.signal);
  topic.publish("first");
  release();
  topic.subscribe(()=>assert.fail("late"),life.signal);
  topic.publish("last");
  assert.deepEqual(seen,["first"]);
});

test("two pane elements have independent insertion, attachment and terminal targets",()=>{
  const a={isConnected:true},b={isConnected:true},calls=[];
  for(const endpoint of [insertInPane,pickPaneFiles,showPaneTerminal]){
    const old=endpoint.bind(a,()=>assert.fail("stale"));
    const release=endpoint.bind(a,()=>{calls.push("a");return true;});
    endpoint.bind(b,()=>false);
    old();
    assert.equal(endpoint.request(b),false);
    assert.equal(endpoint.request(a),true);
    a.isConnected=false;
    assert.equal(endpoint.request(a),false);
    a.isConnected=true;
    endpoint.release(b);release();
    assert.equal(endpoint.request(a),false);
  }
  assert.deepEqual(calls,["a","a","a"]);
});

test("xterm completes replay only at write ACK; stale socket cannot advance the new pane",()=>{
  const calls=[],queue=[];
  const pane={socket:{},revision:0,term:{
    resize:(w,h)=>calls.push([w,h]),write:(bytes,ack)=>{assert.equal(bytes[0],65);queue.push(ack);},
    scrollToBottom:()=>calls.push("bottom")
  }};
  startReplay(pane,{cols:88,rows:27,replayThrough:2});
  const send=revision=>{
    const frame=new ArrayBuffer(9);
    new DataView(frame).setBigInt64(0,BigInt(revision),true);
    new Uint8Array(frame)[8]=65;
    writeFrame(pane,pane.socket,frame,true,()=>calls.push("fit"),()=>calls.push("prompt"),()=>calls.push("schedule"));
  };
  send(1);send(2);send(3);send(4);
  assert.equal(pane.revision,0);
  queue.shift()();assert.equal(pane.replaying,true);
  queue.shift()();assert.equal(pane.replaying,false);
  queue.shift()();pane.socket={};queue.shift()();
  assert.equal(pane.revision,3);
  assert.deepEqual(calls,[[88,27],"bottom","fit","bottom","prompt","bottom","schedule"]);
});

function replayProbe(mode="platform"){
  const writes=[],acks=[],events=[];
  const pane={generation:"1",socket:{},revision:0,view:{effectiveTerminalMode:mode},
    element:{hidden:true},surface:{hidden:false},term:{
      resize:(cols,rows)=>events.push([cols,rows]),scrollToBottom:()=>events.push("bottom"),
      write:(bytes,ack)=>{writes.push(bytes);acks.push(ack);}
    }};
  const hooks=["fit","prompt","schedule","reconnect"].map(event=>()=>events.push(event));
  const frame=(n,bytes,socket=pane.socket)=>{
    const data=new ArrayBuffer(8+bytes.length);
    new DataView(data).setBigInt64(0,BigInt(n),true);
    new Uint8Array(data,8).set(bytes);
    writeFrame(pane,socket,data,false,...hooks);
  };
  const resume=()=>resumeFrames(pane,()=>false,...hooks);
  const start=n=>startReplay(pane,{cols:80,rows:24,replayThrough:n});
  return {pane,writes,acks,events,start,frame,resume};
}

test("hidden platform preserves split bytes and separates replay ACK from live ACK",()=>{
  const {pane,writes,acks,events,start,frame,resume}=replayProbe();
  start(2);
  frame(1,[0xe4]);frame(2,[0xb8,0xad]);
  pane.surface.hidden=true;pane.element.hidden=false;
  resume();frame(3,[27,91]);frame(4,[65]);
  assert.deepEqual([events,writes,pane.revision],[[],[],0]);
  pane.surface.hidden=false;
  resume();resume();
  frame(5,[66]);
  assert.deepEqual(writes.map(b=>[...b]),[[0xe4,0xb8,0xad],[27,91,65],[66]]);
  assert.equal(pane.revision,0);
  acks.shift()();assert.equal(pane.revision,2);assert.equal(pane.replaying,false);
  acks.shift()();assert.equal(pane.revision,4);
  acks.shift()();assert.equal(pane.revision,5);
  assert.deepEqual(events,[[80,24],"fit","prompt","schedule","schedule"]);
});

test("native terminal still drains and reports while both surfaces are hidden",()=>{
  const {pane,writes,acks,events,start,frame,resume}=replayProbe("native");
  pane.surface.hidden=true;
  start(1);frame(1,[65]);frame(2,[66]);
  assert.equal(writes.length,2);
  acks.shift()();acks.shift()();resume();
  assert.deepEqual(events,[[80,24],"fit","prompt","schedule"]);
  assert.equal(pane.revision,2);
});

test("switch generation or socket drops old buffers, frames and late ACKs",()=>{
  for(const change of [pane=>pane.generation+="x",pane=>pane.socket={}]){
    const {pane,writes,acks,start,frame,resume}=replayProbe();
    const first=pane.socket;
    start(0);frame(1,[65]);change(pane);pane.element.hidden=false;resume();
    assert.equal(writes.length,0);
    pane.socket={};start(0);frame(2,[66],first);frame(1,[67]);
    change(pane);acks.shift()();assert.equal(pane.revision,0);
    assert.deepEqual(writes.map(b=>[...b]),[[67]]);
  }
});

test("platform overflow never writes a partial suffix or reconnects in a loop",()=>{
  const {pane,writes,events,start,frame,resume}=replayProbe();
  start(0);
  for(let i=1;i<=65;i++)frame(i,new Uint8Array(8192));
  resume();frame(66,[65]);
  assert.deepEqual([events,writes,pane.revision],[[],[],0]);
  pane.element.hidden=false;resume();resume();
  assert.deepEqual(events,["reconnect"]);
  assert.equal(writes.length,0);
  pane.socket={};start(66);frame(66,[66]);
  assert.deepEqual(writes.map(b=>[...b]),[[66]]);
});
