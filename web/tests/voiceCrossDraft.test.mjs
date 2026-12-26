import assert from "node:assert/strict";
import test from "node:test";
import {readFileSync} from "node:fs";
import {runInNewContext} from "node:vm";
import ts from "typescript";

function compile(path){
  return ts.transpileModule(readFileSync(new URL("../src/"+path+".ts",import.meta.url),"utf8"),
    {compilerOptions:{target:ts.ScriptTarget.ES2022,module:ts.ModuleKind.CommonJS}}).outputText;
}
const drafts={},code=compile("services/voiceEditor");
runInNewContext(compile("components/chat/chatDraft"),{exports:drafts});
function setup(){
  const lib={},store={selectedTopicId:"A"},document={querySelector:()=>null};
  const control=new AbortController();
  const values=new Map();
  let allowed=true;
  const members={A:{id:"a",name:"开发",topicId:"A"},B:{id:"b",name:"小王",topicId:"B"}};
  const target=k=>({key:members[k].id,name:"@"+members[k].name,kind:"agent"});
  const modules={"./api":{request:async()=>allowed},"../store/workbenchStore":store,
    "../components/chat/chatDraft":drafts,"./voiceViews":{openVoiceView:async()=>{bind("B");return true;}}};
  runInNewContext(code,{exports:lib,document,setTimeout,clearTimeout,require:id=>modules[id]});
  const original=lib.address(drafts.emptyDraft(),target("A"),members.A,"检查登录","write");
  values.set("A",original);
  const fields={};
  let constrained=false;
  function bind(k,focus=true){
    store.selectedTopicId=k;
    const draft=values.get(k)??drafts.emptyDraft();
    const field=fields[k]??={getClientRects:()=>[1],isConnected:true,maxLength:1000};
    field.value=draft.text;
    if(focus)document.activeElement=field;
    lib.bindEditor({topic:k,field,draft,ready:true,constrained,targets:[target(k)],
      storedDraft:()=>values.get(k),write:value=>values.set(k,value),
      clearIf:value=>values.get(k)===value&&values.delete(k)});
  }
  bind("A");
  const plan=(prev,operation="replace")=>lib.composeSteps({choices:[members.B],operation,body:operation==="write"?"新任务":""},prev);
  async function start(operation){
    const {steps}=plan(original,operation);
    await steps[0].run(control.signal);
    await steps[1].run(control.signal);
    const result=steps[2].run(control.signal);
    await new Promise(resolve=>setImmediate(resolve));
    return {result};
  }
  return {original,values,plan,start,control,bind,lib,document,fields,deny(){allowed=false;},quote(){constrained=true;bind("A");}};
}

test("cross replacement rejects mixed, prior-call, attachment and quoted drafts before navigation",()=>{
  const {original,values,plan,bind,quote}=setup();
  assert.throws(()=>plan(undefined),/原组/);
  assert.throws(()=>plan({...original}),/原组/);
  for(const change of [{text:original.text+"手写"},{files:[{}]},{reusedAttachments:[{}]},{requestId:"old"}]){
    const changed={...original,...change};
    values.set("A",changed);bind("A");
    assert.throws(()=>plan(original),/原组/);
    if(!change.text)assert.throws(()=>plan(changed),/原组/);
  }
  values.set("A",original);quote();
  assert.throws(()=>plan(original),/原组/);
  assert(!values.has("B"));
});

test("cross replacement only removes source after matching visible focused render",async()=>{
  const {original,values,start,bind}=setup();
  const {result}=await start();
  bind("B",false);
  assert.equal(values.get("A"),original);
  assert.equal(values.get("B").text,"@小王 检查登录");
  bind("B");await result;
  assert(!values.has("A"));
});

test("cancel or stale source rolls back only the tentative destination",async()=>{
  for(const scenario of ["cancel","source","target"]){
    const {original,values,start,bind,control}=setup();
    const {result}=await start();
    const fresh={...original,text:"另写的内容"};
    if(scenario==="source"){values.set("A",fresh);bind("B");}
    else{
      if(scenario==="target")values.set("B",fresh);
      control.abort();
    }
    await assert.rejects(result);
    assert.equal(values.get("A"),scenario==="source"?fresh:original);
    assert.equal(values.get("B"),scenario==="target"?fresh:undefined);
  }
});

test("first cross-group write keeps original, denied or occupied target cannot move it",async()=>{
  const {original,values,start,bind,plan,deny}=setup();
  const {result}=await start("write");
  bind("B");await result;
  assert.equal(values.get("A"),original);
  assert.equal(values.get("B").text,"@小王 新任务");
  bind("A");
  const c=new AbortController();
  const {steps}=plan(original);
  await steps[0].run(c.signal);await steps[1].run(c.signal);
  await assert.rejects(steps[2].run(c.signal),/已有草稿/);
  bind("A");deny();
  await assert.rejects(plan(original).steps[0].run(c.signal));
  assert.equal(values.get("A"),original);
  assert.equal(values.get("B").text,"@小王 新任务");
});

test("Five exact revisions per microphone. Local edits protect mention and undo restores identity",()=>{
  const editModule={};
  runInNewContext(compile("services/voiceEdits"),{exports:editModule,require:()=>drafts,
    window:{prompt:()=>"2",confirm:()=>true}});
  const history=new editModule.VoiceEdits();
  const to={id:"a",name:"小王"};
  let d={...drafts.emptyDraft(),text:"@小王 ",voiceTarget:to,mentions:[{marker:"@",start:0,target:{key:"a",name:"@小王"}}]};
  const all=[d];
  for(let i=0;i<7;i++){
    const next=drafts.replaceText(d,d.text.length,d.text.length,"明天"+i);
    history.record(d,next,"append");all.push(next);d=next;
  }
  const apply=(operation,field={},params={})=>history.apply({operation,body:"",choices:[to],...params},d,field);
  assert.equal(history.count,5);
  assert.throws(()=>apply("remove_selection",{selectionStart:2,selectionEnd:6}));
  assert.equal(apply("remove_selection",{selectionStart:4,selectionEnd:7}).text,d.text.replace("明天0",""));
  assert.equal(apply("edit",{},{original:"明天",body:"周五"}).text,d.text.replace("明天1","周五1"));
  const removed=apply("remove_last");
  assert.equal(removed,all[6]);
  history.record(d,removed,"remove_last");d=removed;
  for(const i of [7,6,5,4,3]){
    const old=apply("undo");assert.equal(old,all[i]);
    history.record(d,old,"undo");d=old;
  }
  assert.throws(()=>apply("undo"));
  assert.throws(()=>apply("remove_last"));
});

test("mobile dictation retains the exact selection and project references after keyboard dismissal",()=>{
  const {lib,values,original,fields,document,bind}=setup();
  const draft={...original,projectPaths:["说明.md"],files:[{}]};
  values.set("A",draft);bind("A");
  document.body={};document.hasFocus=()=>true;
  const field=fields.A;
  field.selectionStart=4;field.selectionEnd=6;
  const desktop=lib.startDictation(),phone=lib.startDictation(true);
  document.activeElement=document.body;
  assert(!desktop.valid());
  assert.equal(phone.insert("请查"),"已插入");
  const next=values.get("A");
  assert.equal(next.text,draft.text.slice(0,4)+"请查"+draft.text.slice(6));
  assert.equal(next.projectPaths,draft.projectPaths);
  assert.equal(next.files,draft.files);
  assert.equal(next.mentions[0].target,draft.mentions[0].target);
});

test("late phone transcript cannot follow a moved caret, new field, group, hidden page or edited draft",()=>{
  for(const change of ["caret","focus","group","hidden","window","edited"]){
    const {lib,values,original,fields,document,bind}=setup();
    document.body={};document.hasFocus=()=>change!=="window";
    const field=fields.A;
    field.selectionStart=field.selectionEnd=field.value.length;
    const phone=lib.startDictation(true);
    if(change==="caret")field.selectionStart--;
    if(change==="focus")document.activeElement={};
    if(change==="group")bind("B");
    if(change==="hidden")document.hidden=true;
    if(change==="edited"){values.set("A",{...original,text:"手改"});bind("A");}
    assert.match(phone.insert("迟到"),/未插入/,change);
    assert.equal(values.get("A").text,change==="edited"?"手改":original.text);
    assert(!values.has("B"));
  }
});
