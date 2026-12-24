import assert from "node:assert/strict";
import test from "node:test";
import {readFileSync} from "node:fs";
import {runInNewContext} from "node:vm";
import ts from "typescript";

const source=readFileSync(new URL("../src/services/voiceQueue.ts",import.meta.url),"utf8");
const {outputText}=ts.transpileModule(source,{compilerOptions:{target:ts.ScriptTarget.ES2022,module:ts.ModuleKind.CommonJS}});
const lib={};
runInNewContext(outputText,{exports:lib,AbortController,Error});
const tick=()=>new Promise(resolve=>setImmediate(resolve));

test("voice queue gates each action and stops on failure",async()=>{
  const seen=[];
  const q=new lib.VoiceQueue(()=>{},reason=>seen.push(reason));
  let accept;
  q.switchTo({label:"open",run:()=>new Promise(resolve=>accept=resolve)},
    {label:"verify",run:async()=>{throw Error("not ready");}},
    {label:"write",run:async()=>seen.push("unexpected")});
  assert.deepEqual(seen,[]);
  accept();
  await tick();
  assert.deepEqual(seen,["not ready"]);
});

test("voice queue cancels pending branches, waits for user, never replays",async()=>{
  const seen=[];
  const q=new lib.VoiceQueue(()=>{},assert.fail);
  const late={label:"late",run:async()=>seen.push("late")};
  let resume,active;
  q.switchTo({label:"load",run:signal=>new Promise(resolve=>{active=signal;resume=resolve;})},late);
  q.switchTo({label:"new",run:async()=>seen.push("new")},{label:"select"},late);
  assert(active.aborted);
  resume();
  await tick();
  q.clear();
  await tick();
  assert.deepEqual(seen,["new"]);
});

test("voice queue publishes the real head, successor and single waiting state",async()=>{
  const seen=[];
  const q=new lib.VoiceQueue(steps=>seen.push(Array.from(steps,s=>[s.label,s.running])),assert.fail);
  let release;
  q.switchTo({label:"核对收件人",run:()=>new Promise(resolve=>release=resolve)},
    {label:"打开 跨项目协作",run:async()=>{}},{label:"等待确认"});
  assert.deepEqual(seen.at(-1),[["核对收件人",true],["打开 跨项目协作",false],["等待确认",false]]);
  release();
  await tick();
  assert.deepEqual(seen.at(-2),[["打开 跨项目协作",true],["等待确认",false]]);
  assert.deepEqual(seen.at(-1),[["等待确认",false]]);
  q.switchTo({label:"选择收件人"});
  assert.deepEqual(seen.at(-1),[["选择收件人",false]]);
  q.clear();
  assert.deepEqual(seen.at(-1),[]);
});
