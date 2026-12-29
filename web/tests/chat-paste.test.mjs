import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
import test from "node:test";
import {runInNewContext} from "node:vm";
import ts from "typescript";

function load(name,require){
  const source=readFileSync(new URL("../src/components/chat/"+name+".ts",import.meta.url),"utf8");
  const exports={};
  runInNewContext(ts.transpileModule(source,{compilerOptions:{module:ts.ModuleKind.CommonJS}}).outputText,
    {exports,require,TextEncoder,File});
  return exports;
}
const drafts=load("chatDraft");
const {planPaste,restorePaste,attachmentLimit}=load("chatPaste",()=>drafts);
const empty=drafts.emptyDraft(), now=new Date(2026,0,2,3,4,5);
const plan=(text,draft=empty,human=false)=>planPaste({files:[],getData(type){
  assert.equal(type,"text/plain");return text;
}},draft,human,now);
const nine=Array(9).fill("文字").join("\r\n"), ten=nine+"\r\n尾行";

test("ignore exactly one final line ending for both thresholds; keep raw file bytes",async()=>{
  for(const end of ["","\r","\n","\r\n"]){
    assert.equal(plan(nine+end),undefined);
    assert.equal(plan("a".repeat(2048)+end),undefined);
    const p=plan(ten+end);
    assert.equal(p.lines,10);
    assert.equal(await p.file.text(),ten+end);
  }
  assert.equal(plan(nine+"\r\n\r\n").lines,10);
  assert.equal(plan("文".repeat(682)+"ab"),undefined);
  assert.equal(plan("文".repeat(683)).file.size,2049);
});
test("same-second filenames skip existing and reused names",()=>{
  const file=plan(ten).file;
  assert.equal(file.name,"pasted-20260102-030405.txt");
  const second=plan(ten,{...empty,files:[file]}).file;
  assert.equal(second.name,"pasted-20260102-030405-2.txt");
  assert.equal(plan(ten,{...empty,files:[file],reusedAttachments:[second]}).file.name,"pasted-20260102-030405-3.txt");
});
test("files take precedence and human targets keep plain text",()=>{
  const files=[new File(["x"],"image.png")];
  assert.equal(planPaste({files,getData(){assert.fail();}},empty,false).files,files);
  const p=plan(ten,empty,true);
  assert.equal(p.kind,"text");assert.equal(p.text,ten);assert.match(p.reason,/8000/);
});
test("reject the extra attachment without truncating the draft",()=>{
  const p=plan(ten),files=Array(20).fill(p.file);
  assert.equal(attachmentLimit(empty,files),undefined);
  assert.match(attachmentLimit(empty,[...files,p.file]),/20/);
  assert.match(attachmentLimit({...empty,reusedAttachments:[{}]},files),/20/);
  assert.equal(files.length,20);
  assert.equal(attachmentLimit(empty,[{size:1024**3}]),undefined);
  assert.match(attachmentLimit(empty,[{size:1024**3},p.file]),/1 GiB/);
});
test("restore only the generated file, preserving references, recipient and later edits",()=>{
  const paste={...plan(ten),start:4,end:5,before:"@收件 甲乙"};
  const other=new File(["other"],paste.file.name);
  const draft={text:paste.before,files:[other,paste.file],requestId:"old",projectPaths:["a.md"],
    mentions:[{start:0,marker:"@",target:{name:"@收件",key:"1"}}]};
  const value=ten.replaceAll("\r\n","\n");
  assert.equal(restorePaste(draft,paste,value.length+4,0),undefined);
  const {next,position}=restorePaste(draft,paste,value.length+5,0);
  assert.equal(next.text,"@收件 "+value+"乙");assert.equal(position,4+value.length);
  assert.equal(next.mentions[0],draft.mentions[0]);assert.equal(next.projectPaths,draft.projectPaths);
  assert.equal(next.files.length,1);assert.equal(next.files[0],other);assert.equal(next.requestId,undefined);
  assert.equal(restorePaste(next,paste,120000,0),undefined);
  assert.equal(restorePaste({...draft,text:draft.text+"丙"},paste,120000,7).next.text,draft.text+"丙"+value);
});
