import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import { runInNewContext } from "node:vm";
import ts from "typescript";

const source=readFileSync(new URL("../src/components/chat/chatDraft.ts",import.meta.url),"utf8");
const exports={};
runInNewContext(ts.transpileModule(source,{compilerOptions:{module:ts.ModuleKind.CommonJS}}).outputText,{exports});
const {applyInput}=exports;
const member={name:"@测试Agent",key:"agent"};
const reference={name:"@组长",key:"leader"};
const changes=(draft,text,caret=text.length,before)=>applyInput(draft,text,caret,before);

test("native input without beforeinput keeps the selected recipient through IME replacements and tail deletion",()=>{
  const prefix="@测试Agent ";
  let draft={text:prefix,mentions:[{start:0,target:member,marker:"@"}],files:[]};
  for (const text of ["n","ni","你","你好","你好呀","你好","你",""]) {
    draft=changes(draft,prefix+text);
    assert.equal(draft.mentions.length,1);
    assert.equal(draft.mentions[0].target,member);
  }
});

test("chat input shifts untouched bindings and drops only the one actually edited",()=>{
  const text="@测试Agent #组长";
  const draft={text,mentions:[{start:0,target:member,marker:"@"},{start:text.indexOf("#"),target:reference,marker:"#"}],files:[]};
  const shifted=changes(draft,"你好 "+text,3);
  assert.deepEqual(Array.from(shifted.mentions,m=>m.start),[3,3+text.indexOf("#")]);
  const edited=changes(shifted,"你好 @测试员Agent #组长",8,{start:100,text:"stale beforeinput"});
  assert.equal(edited.mentions.length,1);
  assert.equal(edited.mentions[0].target,reference);
  assert.equal(edited.mentions[0].start,edited.text.indexOf("#"));
});

test("selection disambiguates identical nearby mentions when one is deleted",()=>{
  const text="@测试Agent @测试Agent";
  const duplicate={name:member.name,key:"other"};
  const draft={text,mentions:[{start:0,target:member,marker:"@"},{start:member.name.length+1,target:duplicate,marker:"@"}],files:[]};
  const before=changes(draft,member.name,0);
  const after=changes(draft,member.name,member.name.length);
  assert.equal(before.mentions[0].target,duplicate);
  assert.equal(after.mentions[0].target,member);
});
