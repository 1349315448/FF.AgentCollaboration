import test from "node:test";
import assert from "node:assert/strict";
import ts from "typescript";
import {readFileSync} from "node:fs";
import {runInNewContext} from "node:vm";

function fixture(environment={}){
  const heard=[],exports={};
  let saved;
  let opens=0;
  class AudioContext{
    constructor(){opens++;}
    state="running";currentTime=0;
    createOscillator(){
      return {frequency:{},connect:g=>g,start(){heard.push(this.frequency.value);},stop(){}};
    }
    createGain(){return {connect(){},gain:{setValueAtTime(){},linearRampToValueAtTime(){},exponentialRampToValueAtTime(){}}};}
  }
  const code=readFileSync(new URL("../src/services/notificationChime.ts",import.meta.url),"utf8");
  runInNewContext(ts.transpileModule(code,{compilerOptions:{module:ts.ModuleKind.CommonJS,target:ts.ScriptTarget.ES2022}}).outputText,
    {exports,AudioContext,...environment,localStorage:{getItem:()=>saved,setItem:(_,v)=>saved=v}});
  return {...exports,heard,opens:()=>opens};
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

function gestures(){
  const events=new Map(),timers=new Map(),idles=new Map();
  let seq=0,now=0;
  const api={
    addEventListener:(key,fn)=>events.set(key,fn),
    removeEventListener:key=>events.delete(key),
    setTimeout:fn=>{timers.set(++seq,fn);return seq;},
    clearTimeout:id=>timers.delete(id),
    requestIdleCallback:fn=>{idles.set(++seq,fn);return seq;},
    cancelIdleCallback:id=>idles.delete(id)
  };
  const c=fixture({window:api,document:api,performance:{now:()=>now}});
  const release=c.bindChimeGestures();
  const fire=(type,isTrusted=true)=>events.get(type)?.({type,isTrusted});
  function run(map){for(const [id,fn] of map){map.delete(id);fn();}}
  return {...c,release,fire,delay:()=>{now+=401;run(timers);},idle:()=>run(idles),watching:()=>events.has("pointermove")};
}

test("首次手势不阻塞，组词时推迟冷启动，重复手势只建一次上下文",()=>{
  const c=gestures();
  c.fire("pointerdown");c.fire("click",false);c.fire("input");
  c.delay();c.idle();assert.equal(c.opens(),0);
  c.fire("click");c.fire("keydown");assert.equal(c.opens(),0);
  assert.equal(c.watching(),true);
  for(const type of ["input","pointermove","compositionupdate"]){
    c.delay();c.fire(type);c.idle();assert.equal(c.opens(),0);
  }
  c.delay();c.idle();c.fire("click");c.delay();c.idle();
  assert.equal(c.opens(),1);assert.equal(c.watching(),false);assert.deepEqual(c.heard,[]);
  c.notifyChime(["approval"],1);assert.deepEqual(c.heard,[523,698]);
  c.release();
});

test("预热前的新通知按偏好播放，忽略旧通知，停用、通话、隐藏、卸载均可取消",()=>{
  const c=gestures();
  c.notifyChime(["approval"],0);
  c.fire("click");c.notifyChime(["reply"],1);assert.equal(c.opens(),0);
  c.notifyChime(["interrupt"],2);c.delay();c.idle();
  assert.deepEqual(c.heard,[330,247]);assert.equal(c.opens(),1);
  c.release();
  for(const stop of [x=>x.setVoiceCallActive(true),x=>x.saveChimes({...x.chimeSettings(),enabled:false}),
    x=>x.fire("visibilitychange"),x=>x.release()]){
    const x=gestures();x.fire("keydown");x.delay();stop(x);x.idle();
    assert.equal(x.opens(),0);assert.equal(x.watching(),false);x.release();
  }
});
