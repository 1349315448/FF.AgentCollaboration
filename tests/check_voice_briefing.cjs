const {chromium}=require("playwright");
const assert=require("node:assert/strict");
const [base,out]=process.argv.slice(2);
require("fs").mkdirSync(out,{recursive:true});
(async()=>{
 const browser=await chromium.launch({executablePath:process.env.CHROME_PATH,args:["--use-fake-device-for-media-stream","--use-fake-ui-for-media-stream"]});
 try{
  for(const width of [390,1440])for(const colorScheme of ["light","dark"]){
   const tag=width+"-"+colorScheme;
   const p=await browser.newPage({viewport:{width,height:width===390?844:900},colorScheme,hasTouch:width===390});
   const errors=[];p.on("pageerror",e=>errors.push(e.message));
   p.setDefaultTimeout(9000);
   async function until(fn){
     for(let i=0;i<80;i++){if(await p.evaluate(fn))return;await p.waitForTimeout(100);}
     throw Error("timeout "+fn+" "+(await p.locator("body").innerText()).slice(-250));
   }
   await p.addInitScript(()=>{
    window.spoken=[];window.tracks=[];window.calls=0;
    Object.defineProperty(window,"SpeechSynthesisUtterance",{value:class {constructor(text){this.text=text;}}});
    Object.defineProperty(window,"speechSynthesis",{value:{
      getVoices:()=>[{localService:true,lang:"zh-CN"}],
      speak:m=>{window.spoken.push(m.text);window.msg=m;},cancel:()=>{window.msg=undefined;}
    }});
    navigator.mediaDevices.getUserMedia=async()=>{
      const ctx=new AudioContext(),sink=ctx.createMediaStreamDestination();
      const tone=ctx.createOscillator(),gain=ctx.createGain();gain.gain.value=0;
      tone.connect(gain).connect(sink);tone.start();
      window.gain=gain;window.tracks.push(...sink.stream.getTracks());window.calls++;
      return sink.stream;
    };
   });
   let alert,settingsId,sessions=0,live;
   await p.route("**/*",r=>r.request().url().startsWith(base)?r.continue():r.abort());
   await p.route("**/api/state*",async r=>{
    const res=await r.fetch(),data=await res.json();
    await r.fulfill({response:res,json:{...data,alerts:alert?[alert]:[]}});
   });
   p.on("request",r=>{if(r.url().endsWith("/voice/availability"))settingsId=r.headers()["x-ff-view"];});
   await p.routeWebSocket(/\/api\/voice\/session\?mode=continuous/,s=>{
    live=s;sessions++;s.onMessage(()=>{});s.send(JSON.stringify({type:"ready",rate:24000}));
   });
   await p.goto(base);
   await p.locator(".voice-toggle").waitFor();
   const shot=async name=>{
     await p.waitForTimeout(380);
     assert(await p.evaluate(()=>document.documentElement.scrollWidth<=innerWidth));
     await p.screenshot({path:out+"/"+tag+"-"+name+".png"});
   };
   const toggle=p.locator(".voice-toggle");
   const stage=p.locator(".voice-state");
   await toggle.click();await stage.filter({hasText:"聆听中"}).waitFor();
   live.send(JSON.stringify({type:"stage",text:"查成员"}));
   await stage.filter({hasText:"查成员"}).waitFor();
   assert.equal((await p.locator(".voice-island").boundingBox()).height,30);
   await shot("stage");
   live.send(JSON.stringify({type:"stage",text:"已切 研发组"}));
   await stage.filter({hasText:"已切"}).waitFor();await shot("switched");
   await stage.filter({hasText:"聆听中"}).waitFor();
   await p.getByRole("button",{name:"挂断",exact:true}).click();
   if(width===390){
    await p.locator(".mobile-navigation button").filter({hasText:"设置"}).click();
    await p.locator(".settings-index button").filter({hasText:"语音助手"}).click();
   }else{
    await p.click("#open-settings");await p.click("#settings-category-voice");
   }
   const root=p.locator(".voice-settings");
   await root.getByLabel("称呼",{exact:true}).fill("Boss");
   await root.getByLabel("说话风格").selectOption("warm");
   await root.getByLabel("自定义口吻").fill("先说结论");
   await root.getByLabel("说话风格").evaluate(e=>e.scrollIntoView({block:"center"}));
   await shot("persona");
   await root.getByText("保存语音设置",{exact:true}).click();
   await root.getByText("已保存语音设置").waitFor();
   const local=root.getByLabel("本机语音汇报"),arm=root.getByLabel(/免提在岗/);
   assert(!await local.isChecked()&&!await arm.isChecked());
   await local.check();
   await arm.click();
   await until(()=>document.querySelector(".voice-settings input[type=checkbox]:checked")&&window.calls===2);
   await arm.evaluate(e=>e.scrollIntoView({block:"center"}));
   await shot("standby");
   assert(await arm.isChecked(),await root.innerText());
   if(width===390)await p.locator(".mobile-navigation button").filter({hasText:"群聊"}).click();
   else await p.keyboard.press("Escape");
   const topic=(await (await p.request.get(base+"/api/state")).json()).topics.find(t=>t.name==="设计组");
   async function fire(id){
     alert={id,kind:"approval",title:"待审批",messageId:id,sender:"小林",topicId:topic.id,topicName:topic.name,project:topic.project,createdAt:new Date().toISOString()};
     await p.evaluate(()=>window.dispatchEvent(new Event("ff:state-changed")));
   }
   await fire("alert1");
   await until(()=>window.spoken.length===1);
   await p.getByText("切去看看").waitFor();await shot("briefing");
   assert.deepEqual(await p.evaluate(()=>window.spoken),["Boss，有新待审批"]);
   await p.evaluate(()=>window.msg.onend());
   await stage.filter({hasText:"等你接话"}).waitFor();
   await shot("answer");
   const start=Date.now();
   if(tag==="390-light"){
     await stage.waitFor({state:"hidden",timeout:13500});
     assert(Date.now()-start>=10800);
     assert.equal(sessions,1);
   }else if(tag==="390-dark"){
     await p.evaluate(()=>{Object.defineProperty(document,"hidden",{configurable:true,value:true});document.dispatchEvent(new Event("visibilitychange"));});
   }else if(tag==="1440-light"){
     await p.evaluate(()=>window.dispatchEvent(new Event("ff:privacy-locked")));
   }else{
     await p.evaluate(()=>window.gain.gain.value=.1);
     await stage.filter({hasText:"聆听中"}).waitFor();
     assert.equal(sessions,2);
     live.send(JSON.stringify({type:"end",outcome:"executed"}));
   }
   await until(()=>window.tracks.every(t=>t.readyState==="ended"));
   assert.deepEqual(errors,[]);
   console.log("PASS",tag,"30px / 2s / persona / local speech / answer / release",Date.now()-start,"ms",sessions,"sessions incl manual");
   await p.close();
  }
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
