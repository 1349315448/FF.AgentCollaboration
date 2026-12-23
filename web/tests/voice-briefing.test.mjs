import assert from "node:assert/strict";
import test from "node:test";
import {createServer} from "vite";

test("local voice reports use only safe labels, trusted gestures and offline voices, with call mute and cooldown",async()=>{
  const server=await createServer({configFile:false,server:{middlewareMode:true,ws:false},
    optimizeDeps:{noDiscovery:true},logLevel:"error"});
  try{
    const mod=await server.ssrLoadModule("/src/services/voiceBriefing.ts");
    const chime=await server.ssrLoadModule("/src/services/notificationChime.ts");
    const storage=new Map(),spoken=[];
    const synth={getVoices:()=>[{lang:"zh-CN",localService:false}],speak:m=>spoken.push(m)};
    globalThis.SpeechSynthesisUtterance=class{constructor(text){this.text=text;}};
    globalThis.window={speechSynthesis:synth,setTimeout};
    globalThis.document={hidden:false};
    Object.defineProperty(globalThis,"localStorage",{configurable:true,value:{getItem:k=>storage.get(k),setItem:(k,v)=>storage.set(k,v)}});
    assert.equal(mod.briefingEnabled(),false);
    assert.equal(mod.standby(),false);
    assert.equal(mod.answerMs,12000);
    assert.equal(mod.briefingText("reply","Alex"),"");
    assert.equal(mod.briefingText("interrupt"),"有任务异常停工");
    assert.equal(mod.briefingText("completed","@小林","Boss"),"Boss，小林完成了任务");
    assert.equal(mod.briefingText("completed","D:/secret.txt","sk-123"),"有任务已完成");
    const rows=[{id:"0",kind:"reply",topicId:"t"},{id:"1",kind:"approval",topicId:"t",sender:"Alice",title:"sk-secret",subtitle:"D:/data"}];
    mod.saveBriefing(true);
    mod.unlockBriefing({isTrusted:false});
    assert.equal(mod.brief(rows,0),false);
    mod.unlockBriefing({isTrusted:true});
    assert.equal(mod.brief(rows,0),false);
    synth.getVoices=()=>[{lang:"zh-CN",localService:true}];
    chime.setVoiceCallActive(true);
    assert.equal(mod.brief(rows,0),false);
    chime.setVoiceCallActive(false);
    mod.setAddress("Boss");
    assert.equal(mod.brief(rows,0),true);
    assert.equal(mod.briefingNotice(),"1");
    assert.equal(spoken[0].text,"Boss，有新待审批");
    spoken[0].onend();
    assert.equal(mod.brief(rows,14999),false);
    assert.equal(mod.brief(rows,15000),true);
    spoken[1].onend();
    assert.equal(spoken.length,2);
  }finally{
    for(const k of ["window","document","localStorage","SpeechSynthesisUtterance"])delete globalThis[k];
    await server.close();
  }
});
