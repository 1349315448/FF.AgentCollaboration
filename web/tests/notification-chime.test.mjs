import test from "node:test";
import assert from "node:assert/strict";
import ts from "typescript";
import {readFileSync} from "node:fs";
import {runInNewContext} from "node:vm";

function fixture(){
  const heard=[],exports={};
  let saved;
  class AudioContext{
    state="running";currentTime=0;
    createOscillator(){
      return {frequency:{},connect:g=>g,start(){heard.push(this.frequency.value);},stop(){}};
    }
    createGain(){return {connect(){},gain:{setValueAtTime(){},linearRampToValueAtTime(){},exponentialRampToValueAtTime(){}}};}
  }
  const code=readFileSync(new URL("../src/services/notificationChime.ts",import.meta.url),"utf8");
  runInNewContext(ts.transpileModule(code,{compilerOptions:{module:ts.ModuleKind.CommonJS,target:ts.ScriptTarget.ES2022}}).outputText,
    {exports,AudioContext,localStorage:{getItem:()=>saved,setItem:(_,v)=>saved=v}});
  return {...exports,heard};
}

test("提示音按优先级合并、冷却、偏好和通话状态播放",async()=>{
  const c=fixture();
  c.unlockChimes();
  c.notifyChime(["reply"],0);
  c.notifyChime(["approval","interrupt"],1);
  c.notifyChime(["approval"],10000);
  assert.deepEqual(c.heard,[330,247]);
  c.notifyChime(["approval"],10001);
  c.saveChimes({...c.chimeSettings(),reply:true});
  c.notifyChime(["completed"],20001);
  c.setVoiceCallActive(true);
  c.notifyChime(["interrupt"],30001);
  await assert.rejects(c.previewChime("reply"));
  c.setVoiceCallActive(false);
  c.saveChimes({...c.chimeSettings(),enabled:false});
  c.notifyChime(["approval"],40001);
  await c.previewChime("reply");
  assert.deepEqual(c.heard,[330,247,523,698,660,660]);
});

test("本组卡片在视口内才静默，普通回复不因卡片滚出视口打扰",()=>{
  const {shouldAnnounce:f}=fixture();
  for(const kind of ["approval","interrupt"]){
    assert.equal(f(kind,true,false,false,true),false);
    assert.ok(f(kind,true,false,false,false)&&f(kind,true,true,false,true)&&f(kind,true,false,true,true)&&f(kind,false,false,false,true));
  }
  for(const kind of ["reply","completed"])assert.equal(f(kind,true,false,false,false),false);
});
