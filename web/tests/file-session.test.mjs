import test from "node:test";
import assert from "node:assert/strict";
import {readFileSync} from "node:fs";
import {runInNewContext} from "node:vm";
import ts from "typescript";

function session() {
  const source=readFileSync(new URL("../src/components/inspector/workspaceFiles.ts",import.meta.url),"utf8");
  const {outputText}=ts.transpileModule(source,{compilerOptions:{module:ts.ModuleKind.CommonJS,target:ts.ScriptTarget.ES2022}});
  const requests=[],exports={};
  const mocks={
    react:{useSyncExternalStore:(_,read)=>read()},
    "../../services/api":{request:()=>new Promise(resolve=>requests.push(resolve))},
    "../../services/workbenchPage":{onRecoverDrafts(){}},
    "../../services/feedback":{confirmAction:()=>Promise.resolve(mocks.allow)}
  };
  runInNewContext(outputText,{exports,require:name=>mocks[name],URLSearchParams,window:{addEventListener(){}}});
  return {editor:exports.useEditor("fixture").session,requests,mocks};
}
test("single file ignores stale reads even after returning to the original path",async()=>{
  const {editor,requests}=session();
  for(let i=0;i<10;i++) await editor.open(String(i));
  await editor.open("0");
  requests.at(-1)({content:"new"});
  requests[0]({content:"old"});
  await new Promise(resolve=>setImmediate(resolve));
  assert.equal(editor.read().file.content,"new");
});
test("switching a draft requires consent and saving blocks navigation",async()=>{
  const {editor,mocks}=session();
  await editor.open("first");
  editor.update("first",{draft:"changed"});
  assert.equal(await editor.open("next"),false);
  assert.equal(editor.read().draft,"changed");
  mocks.allow=true;
  editor.update("first",{saving:true});
  assert.equal(await editor.open("next"),false);
  assert.equal(editor.read().path,"first");
  editor.update("first",{saving:false});
  assert.equal(await editor.open("next"),true);
  assert.equal(editor.read().path,"next");
});
