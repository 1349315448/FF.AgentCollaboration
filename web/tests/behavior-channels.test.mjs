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
const {startReplay,writeFrame}=load("services/terminalReplay");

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
