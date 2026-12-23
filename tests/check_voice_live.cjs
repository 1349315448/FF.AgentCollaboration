const {chromium}=require('playwright');
const assert=require('node:assert/strict');
const input=require("node:readline").createInterface({input:process.stdin});
const [base,out]=process.argv.slice(2);
function mode(value){return new Promise(resolve=>{input.once("line",resolve);console.log("mode "+value);});}
(async()=>{
 const browser=await chromium.launch({executablePath:process.env.CHROME_PATH,
    args:["--use-fake-device-for-media-stream","--use-fake-ui-for-media-stream"]});
 try{
  for(const width of [1440,390])for(const colorScheme of ["dark","light"]){
   await mode("idle");
   const p=await browser.newPage({viewport:{width,height:width===390?844:900},hasTouch:width===390,colorScheme});
   const errors=[];
   p.on("pageerror",e=>errors.push(e.message));
   p.setDefaultTimeout(10000);
   await p.route("**/*",r=>r.request().url().startsWith(base)?r.continue():r.abort());
   await p.addInitScript(()=>{
     window.tracks=[];
     const get=navigator.mediaDevices.getUserMedia.bind(navigator.mediaDevices);
     navigator.mediaDevices.getUserMedia=async options=>{
       if(window.simulate){
         const ctx=new AudioContext(),osc=ctx.createOscillator(),level=ctx.createGain(),out=ctx.createMediaStreamDestination();
         osc.connect(level);level.connect(out);osc.start();level.gain.value=0;
         window.simulate={ctx,level};window.tracks.push(...out.stream.getTracks());
         return out.stream;
       }
       const stream=await get(options);window.tracks.push(...stream.getTracks());return stream;
     };
   });
   let view;
   p.on("request",r=>{if(r.url().endsWith("/api/voice/availability"))view=r.headers()["x-ff-view"];});
   let alert=null,duplicate=false;
   await p.route("**/api/state*",async r=>{
     const response=await r.fetch(),data=await response.json();
     await r.fulfill({response,json:{...data,alerts:alert?[alert]:[]}});
   });
   await p.route("**/api/voice/eligible",async r=>{
     const response=await r.fetch(),data=await response.json();

     await r.fulfill({response,json:duplicate?false:data});
   });
   const requests=[];
   p.on("request",r=>{if(/voice\/(confirm|cancel)$/.test(r.url()))requests.push(r.url().split("/").pop());});
   await p.goto(base);
   const toggle=p.locator(".voice-toggle"),field=p.locator("#group-chat-input");
   const original="请核对研发排期\n这段草稿暂时不发";
   await toggle.waitFor();
   assert.equal(await toggle.getAttribute("title"),"语音助手 (Alt+Space)");
   const rect=await toggle.boundingBox();
   assert.deepEqual([rect.width,rect.height],[28,28]);
   await field.fill(original);await field.blur();
   const island=p.locator(".voice-island"),card=p.locator(".voice-confirm"),count=p.locator(".voice-countdown");
   const listen=p.locator('[data-state="listening"].voice-island').getByText(/聆听中/);
   const stop=p.getByRole("button",{name:"挂断",exact:true});
   async function shot(label){
     await p.waitForTimeout(220);
     assert.ok(await field.isVisible());
     assert.equal(await field.inputValue(),original);
     assert.equal(await p.locator(".voice-island textarea,#voice-input-slot,.voice-mic").count(),0);
     assert.ok(await p.evaluate(()=>document.documentElement.scrollWidth<=innerWidth));
     if(width===390 && ["quiet","speaking","playing","muted","both","short","countdown"].includes(label)){
       const overlaps=await p.evaluate(()=>{
         const controls=[...document.querySelectorAll(".project-switcher-button,.topbar-right,.chat-header button")];
         return [...document.querySelectorAll(".voice-island,.global-island")].flatMap(item=>{
           const r=item.getBoundingClientRect();
           return controls.filter(c=>{
             const b=c.getBoundingClientRect();
             return b.width && b.left<r.right && b.right>r.left && b.bottom>r.top && b.top<r.bottom;
           }).map(c=>c.className);
         });
       });
       assert.deepEqual(overlaps,[],label+":"+overlaps);
     }
     await p.screenshot({path:out+"/"+width+"-"+label+"-"+colorScheme+".png"});
   }
   async function closed(){
     await p.waitForFunction(()=>window.tracks.length&&window.tracks.every(t=>t.readyState==="ended"));
     await p.waitForTimeout(200);
   }
   async function start(which){
     await mode(which);await toggle.click();
   }
   async function once(btn,expected){
     const n=requests.length;
     await Promise.all([p.waitForResponse(r=>r.url().endsWith("/voice/"+expected)),
       btn.evaluate(b=>{b.click();b.click();})]);
     assert.deepEqual(requests.slice(n),[expected]);
   }
   await shot("idle");
   if(width===1440){
     for(const key of ["Space","Alt+Space"]){
       if(key==="Alt+Space")await field.focus();
       await p.keyboard.press(key);await listen.waitFor();
       await p.keyboard.press("Escape");await closed();
     }
   }
   await p.evaluate(()=>window.simulate=true);
   await start("ui-feedback");
   await island.getByText(/连接中/).waitFor();
   await listen.waitFor();
   const meter=island.locator(".voice-meter");
   await island.locator('.voice-meter[data-sound=false]').waitFor();
   assert.equal(await meter.locator("i").count(),5);
   assert.equal((await island.boundingBox()).height,30);
   assert.equal(await meter.evaluate(el=>getComputedStyle(el.firstChild).animationName),"voice-breathe");
   await shot("quiet");
   if(width===390&&colorScheme==="light")await island.getByText(/未识别/).waitFor();
   await p.evaluate(()=>window.simulate.level.gain.value=.18);
   await island.locator('.voice-meter[data-sound=true]').waitFor();
   await island.getByText(/聆听中/).waitFor();await shot("speaking");
   assert.ok(await island.locator(".voice-state").evaluate(el=>el.offsetHeight<=Math.ceil(parseFloat(getComputedStyle(el).lineHeight))));
   await shot("input");
   await p.evaluate(()=>window.simulate.level.gain.value=0);
   await island.getByText(/理解中/).waitFor();
   await shot("waiting");
   await island.getByText("播报中").waitFor();
   await island.locator('.voice-meter[data-sound=true]').waitFor();
   assert.equal(await meter.evaluate(el=>getComputedStyle(el).color),"rgb(103, 232, 249)");
   await shot("playing");
   await p.emulateMedia({reducedMotion:"reduce"});
   assert.equal(await meter.evaluate(el=>getComputedStyle(el.firstChild).transitionDuration),"0s");
   await p.emulateMedia({reducedMotion:"no-preference"});
   await listen.waitFor();
   await stop.click();await closed();
   await p.evaluate(()=>{void window.simulate.ctx.close();window.simulate=false;});
   await start("ui-empty");await island.getByText(/未识别/).waitFor();await closed();
   console.log("PASS",width,colorScheme,"ready gate, breathing/sound, vendor speech, waiting, playback, no-audio");
   await start("idle");await listen.waitFor();await shot("listen");
   if(width===390)assert.equal((await island.boundingBox()).y,8);
   assert.equal(await island.evaluate(el=>getComputedStyle(el).borderRadius),"999px");
   const mute=island.locator(".voice-body");
   await mute.click();
   assert.equal(await mute.getAttribute("aria-pressed"),"true");
   assert.ok(await p.evaluate(()=>!window.tracks.at(-1).enabled));
   assert.equal(await meter.evaluate(el=>getComputedStyle(el.firstChild).animationName),"none");
   await shot("muted");
   await mute.click();
   assert.ok(await p.evaluate(()=>window.tracks.at(-1).enabled));
   alert={id:"fixture",kind:"approval",title:"待审批",sender:"测试",messageId:"fixture",
     topicId:"elsewhere",topicName:"交付组",project:"Project",createdAt:new Date().toISOString()};
   await p.evaluate(()=>window.dispatchEvent(new Event("ff:state-changed")));
   await p.locator(".global-island").waitFor();
   await p.locator(".global-island").evaluate(el=>Promise.all(el.getAnimations().map(a=>a.finished)));
   await shot("both");
   if(width===390){
     const positions=()=>p.evaluate(()=>[document.querySelector(".global-island").getBoundingClientRect().top,
       document.querySelector(".voice-island").getBoundingClientRect().top-document.querySelector(".global-island").getBoundingClientRect().bottom]);
     assert.deepEqual(await positions(),[8,6]);
     await p.evaluate(()=>{
       Object.defineProperties(visualViewport,{offsetTop:{configurable:true,value:134},height:{configurable:true,value:420}});
       visualViewport.dispatchEvent(new Event("resize"));visualViewport.dispatchEvent(new Event("scroll"));
     });
     await shot("keyboard");assert.deepEqual(await positions(),[142,6]);
     await p.evaluate(()=>{delete visualViewport.offsetTop;delete visualViewport.height;visualViewport.dispatchEvent(new Event("resize"));});
   }
   assert.ok(await island.evaluate(el=>el.getBoundingClientRect().top>=document.querySelector(".global-island").getBoundingClientRect().bottom));
   alert=null;await p.evaluate(()=>window.dispatchEvent(new Event("ff:state-changed")));
   await stop.click();await closed();
   await start("ui-echo");await island.getByText("播报中").waitFor();await mute.click();
   await island.getByText(/已静音/).waitFor();
   assert.ok(await p.evaluate(()=>!window.tracks.at(-1).enabled));
   await stop.click();await closed();

   await start("ui-long");await card.waitFor();await closed();
   const preview=card.locator(".voice-preview"),expand=card.locator(".voice-expand");
   await card.getByLabel("展开全文").waitFor();
   assert.equal(await expand.getAttribute("aria-expanded"),"false");
   assert.ok(await preview.evaluate(el=>el.scrollHeight>el.clientHeight+1&&el.clientHeight===48));
   assert.equal((await island.boundingBox()).width,width===390?370:860);
   assert.equal(await island.evaluate(el=>getComputedStyle(el).borderRadius),"10px");
   await shot("long");
   await expand.click();
   await card.getByLabel("收起全文").waitFor();
   assert.equal(await expand.getAttribute("aria-expanded"),"true");
   assert.ok(await preview.evaluate(el=>{
     const box=el.getBoundingClientRect(),actions=el.parentElement.querySelector(".voice-actions").getBoundingClientRect();
     return getComputedStyle(el).webkitLineClamp==="none"&&el.clientHeight>48&&el.clientHeight<=260&&
       box.right<=actions.left&&Math.abs(actions.top-box.top)<1&&actions.right<=innerWidth;
   }));
   await shot("long-expanded");
   assert.ok(await preview.evaluate(el=>{
     el.scrollTop=el.scrollHeight;
     return el.scrollTop+el.clientHeight>=el.scrollHeight-1;
   }));
   await expand.click();
   assert.equal(await expand.getAttribute("aria-expanded"),"false");
   assert.deepEqual(await preview.evaluate(el=>[el.clientHeight,el.scrollTop]),[48,0]);
   await once(card.getByText("取消",{exact:true}),"cancel");
   await card.waitFor({state:"hidden"});
   await start("ui-short");
   await card.getByText(/确认研发安排/).waitFor();await closed();await shot("short");
   assert.equal(await expand.count(),0);
   assert.ok((await island.boundingBox()).width<(width===390?370:860));
   assert.deepEqual(await card.locator("button").allTextContents(),["取消","发送"]);
   assert.doesNotMatch(await card.innerText(),/改说|×/);
   const layout=await island.evaluate(el=>{
     const preview=el.querySelector(".voice-preview"),actions=el.querySelector(".voice-actions");
     const a=preview.getBoundingClientRect(),b=actions.getBoundingClientRect();
     return {height:el.offsetHeight,lines:preview.scrollHeight/parseFloat(getComputedStyle(preview).lineHeight),
       aligned:a.right<=b.left&&Math.abs(a.top+a.height/2-b.top-b.height/2)<1&&b.right<=innerWidth};
   });
   console.log("short",width,colorScheme,layout);
   assert.ok(layout.aligned&&layout.lines===1&&layout.height===42);
   await once(card.getByText("发送",{exact:true}),"confirm");
   await p.getByText("已发送",{exact:true}).first().waitFor();
   await start("ui-short");await card.waitFor();
   await once(card.getByText("取消",{exact:true}),"cancel");
   await closed();
   await p.evaluate(()=>localStorage.setItem("ff.voiceAutoSend.v1","true"));
   await start("ui-risk");await card.waitFor();await closed();
   await p.keyboard.press("Escape");await card.waitFor({state:"hidden"});
   duplicate=true;
   await start("ui-short");await card.waitFor();await closed();
   assert.equal(await count.count(),0);
   await p.keyboard.press("Escape");await card.waitFor({state:"hidden"});duplicate=false;
   for(const action of ["撤回","Escape","hidden","lock","pagehide"]){
     const n=requests.length;
     await start("ui-short");await count.waitFor();await closed();
     const cancelled=p.waitForRequest(r=>r.url().endsWith("/voice/cancel"));
     if(action==="撤回")await count.getByText("撤回").click();
     else if(action==="Escape")await p.keyboard.press("Escape");
     else await p.evaluate(which=>{
       if(which==="hidden"){
         Object.defineProperty(document,"hidden",{configurable:true,value:true});
         document.dispatchEvent(new Event("visibilitychange"));
         delete document.hidden;
       }else if(which==="lock"){
         window.dispatchEvent(new Event("ff:privacy-locked"));
       }else window.dispatchEvent(new Event("pagehide"));
     },action);
     await count.waitFor({state:"hidden"});
     await cancelled;
     if(action==="lock"){
       await Promise.all([p.waitForEvent("load"),p.evaluate(()=>window.dispatchEvent(new Event("ff:privacy-unlocked")))]);
       await toggle.waitFor();
       await field.fill(original);await field.blur();
     }
     if(action==="pagehide")await p.evaluate(()=>window.dispatchEvent(new PageTransitionEvent("pageshow",{persisted:true})));
     await p.waitForTimeout(300);
     console.log("guard",action,requests.slice(n));
     assert.deepEqual(requests.slice(n),["cancel"],action);
   }
   await start("ui-short");await count.getByText("3s").waitFor();
   await shot("countdown");
   await count.getByText("2s").waitFor();await count.getByText("1s").waitFor();
   await island.getByText("已发送").waitFor();
   assert.equal(requests.filter(x=>x==="confirm").length,2);
   await start("quota");await island.getByText(/额度已尽/).waitFor();
   await shot("quota");await closed();
   assert.equal(await toggle.count(),0);
   assert.deepEqual(errors,[]);
   // Reset the synthetic quota case via this same live page.
   assert.ok(view);
   assert.ok(await p.evaluate(async id=>{
     const headers={"X-FF-View":id,"Content-Type":"application/json"};
     const value=await (await fetch("/api/voice/settings",{headers})).json();
     return !value.enabled&&(await fetch("/api/voice/settings",{headers,method:"PUT",body:JSON.stringify({...value,enabled:true})})).ok;
   },view));
   console.log("PASS",width,colorScheme);
   await p.close();
  }
 }finally{await browser.close();input.close();}
})().catch(e=>{console.error(e);process.exitCode=1;input.close();});
