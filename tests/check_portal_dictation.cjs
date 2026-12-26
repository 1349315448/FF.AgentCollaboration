const {chromium}=require("playwright");
const {fakeInput}=require("./voice_input.cjs");
const assert=require("node:assert/strict");
const {origin,code,spki,output}=JSON.parse(require("node:fs").readFileSync(0,"utf8"));
(async()=>{
 const browser=await chromium.launch({executablePath:process.env.CHROME_PATH,
   args:["--ignore-certificate-errors-spki-list="+spki,"--use-fake-device-for-media-stream","--use-fake-ui-for-media-stream","--disable-background-networking"]});
 const p=await browser.newPage({viewport:{width:390,height:844},hasTouch:true,isMobile:true,ignoreHTTPSErrors:true});
 p.setDefaultTimeout(8500);
 const shot=name=>p.screenshot({path:output+"/"+name+".png"});
 const errors=[];
 try{
  await fakeInput(p);
  await p.addInitScript(()=>{
    window.trace=[];
    const get=navigator.mediaDevices.getUserMedia.bind(navigator.mediaDevices);
    navigator.mediaDevices.getUserMedia=async opts=>{
      if(window.mode?.startsWith("auth")){
        window.dispatchEvent(new Event("blur"));
        if(mode==="authfield")document.querySelector("#group-chat-input").blur();
        await new Promise(resolve=>setTimeout(resolve,450));
      }
      if(window.mode==="authmove")document.querySelector("#group-chat-input").setSelectionRange(7,7);
      if(window.mode==="interrupt")document.dispatchEvent(new Event("visibilitychange"));
      return get(opts);
    };
    const post=MessagePort.prototype.postMessage;
    MessagePort.prototype.postMessage=function(m,...rest){
      if(m?.type==="data"&&typeof m.data==="string")window.trace.push(JSON.parse(m.data).type);
      if(window===top&&m?.type==="socket-data"&&typeof m.data==="string"&&m.data.startsWith("{")){
        const kind=JSON.parse(m.data).type;
        window.trace.push(kind);
        if(window.mode==="slow"&&kind==="ready"){
          setTimeout(()=>post.call(this,m,...rest),950);return;
        }
        // Simulate an invalid early response without ever letting interim text become final.
        if(window.mode==="early"&&kind==="partial")m={...m,data:JSON.stringify({type:"transcript",text:"提前返回"})};
      }
      return post.call(this,m,...rest);
    };
    if(window===top)window.RTCPeerConnection=undefined;
    window.addEventListener("ff:voice-stop",()=>trace.push("stop"));
    window.addEventListener("blur",()=>trace.push("blur"));
  });
  p.on("pageerror",e=>errors.push(e.message));
  await p.goto(origin+"/portal");
  await p.goto(origin+"/portal#"+code);
  const app=p.frameLocator("iframe[title='FF 工作台']");
  const field=app.locator("#group-chat-input"),btn=app.locator(".voice-toggle[data-mode=mic]");
  await btn.waitFor({timeout:33000});
  const frame=p.frames().find(f=>f.url().includes("/portal/app"));
  const cdp=await p.context().newCDPSession(p);
  const touch=(type,dy=0)=>cdp.send("Input.dispatchTouchEvent",{type,touchPoints:["touchEnd","touchCancel"].includes(type)?[]:[{x,y:y+dy}]});
  let x,y;
  const switchTo=async name=>{
    await app.locator(".mobile-navigation button").filter({hasText:"小组"}).evaluate(b=>b.click());
    await app.locator(".mobile-topic-card").filter({hasText:name}).evaluate(b=>b.click());
    await field.waitFor();
  };
  if(!await app.getByText("需要回复的消息",{exact:true}).count())await switchTo("听写测试");
  await app.getByText("需要回复的消息",{exact:true}).first().waitFor();

  await field.fill("#小林");
  await app.locator("#chat-recipients").getByText("小林").first().tap();
  const draft=await field.inputValue(),text="让全栈修登录，先别发布";
  assert.equal(draft,"#小林 ");
  const status=app.locator(".voice-inline-status");
  const result=app.locator(".voice-notice");
  async function run(mode,expected){
    const b=await btn.boundingBox();x=b.x+b.width/2;y=b.y+b.height/2;
    await p.evaluate(test=>{window.trace=[];window.mode=test;},mode);
    await frame.evaluate(test=>{window.mode=test;window.trace=[];window.framesLeft=test==="silence"?0:24;},mode);
    await touch("touchStart");
    if(mode==="authshort")await p.waitForTimeout(70);
    else if(mode==="slow")await p.waitForTimeout(600);
    else if(mode==="early")await result.waitFor();
    else if(mode==="authmove")await p.waitForTimeout(1150);
    else if(mode!=="interrupt"){
      await status.filter({hasText:"听写中"}).waitFor({state:"attached"});
      await app.locator(".dictation-preview").filter({hasText:"让全栈修"}).waitFor();
      await p.waitForTimeout(300);
      if(mode==="auth")await shot("hold");
      if(mode==="blurfield")await field.blur();
      if(mode==="selection")await field.evaluate(el=>el.setSelectionRange(7,7));
      if(mode==="blurwin")await frame.evaluate(()=>window.dispatchEvent(new Event("blur")));
      if(mode==="swipe")await touch("touchMove",-70);
      if(mode==="hidden")await frame.evaluate(()=>{
        Object.defineProperty(document,"hidden",{value:true,configurable:true});
        document.dispatchEvent(new Event("visibilitychange"));
      });
      if(mode==="edited")await field.fill("手动修改");
    }
    if(mode==="selection"||mode==="early"){
      await result.waitFor();
      assert.equal(await btn.getAttribute("aria-pressed"),"false");
      assert.equal(await btn.locator(".voice-mic-hint").count(),0);
      await shot(mode+"-before-up");
    }
    await touch(mode==="cancel"?"touchCancel":"touchEnd");
    if(mode==="hidden")await frame.evaluate(()=>{
      delete document.hidden;
      document.dispatchEvent(new Event("visibilitychange"));
    });
    await p.waitForTimeout(mode==="authshort"?850:350);
    await result.waitFor({timeout:4500});
    const meta=await frame.evaluate(()=>({
      trace:trace.filter(x=>x!=="audio"),audio:trace.filter(x=>x==="audio").length,
      notice:document.querySelector(".voice-notice")?.textContent,
      live:tracks.filter(t=>t.readyState==="live").length,
      active:document.querySelector(".voice-toggle[data-mode=mic]").getAttribute("aria-pressed")}));
    const rx=await p.evaluate(()=>window.trace);
    console.log(mode,JSON.stringify({...meta,rx}));
    assert.equal(meta.live,0);
    assert.equal(meta.active,"false");
    assert.equal(await field.inputValue(),expected);
    assert.equal(await app.locator(".dictation-preview").count(),0);
    assert(meta.notice);
    const ok=["auth","authfield","blurfield","reply","empty","slow"].includes(mode);
    const commits=meta.trace.filter(t=>t==="commit").length;
    if(mode==="authmove")assert(commits<=1&&/未插入/.test(meta.notice));
    else assert.equal(commits,ok||mode==="silence"?1:0);
    if(ok){
      assert.equal(rx.filter(t=>t==="transcript").length,1);
      assert.equal(meta.notice,"已插入");
      if(mode!=="empty")assert(await app.locator(".chat-editor-highlight").getByText("#小林",{exact:true}).count()>0);
    }else if(mode!=="authmove")assert(!rx.includes("transcript"));
    if(mode==="early")assert.match(meta.notice,/完整听写/);
    if(mode==="silence")assert.match(meta.notice,/未识别/);
    if(["auth","authfield","silence","reply","selection"].includes(mode))await shot(mode);
    await p.waitForTimeout(220);
  }
  await run("auth",draft+text);
  for(const test of ["authfield","blurfield","slow","selection","authmove","early","blurwin","swipe","cancel","silence","authshort","interrupt","hidden","edited"]){
    await field.focus();
    await field.evaluate(el=>el.setSelectionRange(4,7));
    const before=await field.inputValue();
    await run(test,test.endsWith("field")||test==="slow"?before.slice(0,4)+text+before.slice(7):test==="edited"?"手动修改":before);
  }
  await field.fill("");await field.blur();await run("empty",text);
  await field.fill("");
  await app.getByRole("button",{name:/回复给/}).first().tap();
  await app.getByRole("button",{name:"取消引用回复"}).waitFor();
  await field.focus();
  await p.keyboard.press("End");
  await p.keyboard.insertText(" #小林");
  await app.locator("#chat-recipients").getByText("小林").first().tap();
  await run("reply",await field.inputValue()+text);
  assert(await app.getByRole("button",{name:"取消引用回复"}).isVisible());
  const saved=await field.inputValue();
  await frame.evaluate(()=>{window.mode="switch";window.trace=[];window.framesLeft=16;});
  await touch("touchStart");
  await app.locator(".dictation-preview").waitFor();
  await switchTo("另一组");
  await touch("touchEnd");
  await p.waitForTimeout(550);
  assert.equal(await field.inputValue(),"");
  assert(await frame.evaluate(()=>!trace.includes("commit")&&tracks.every(t=>t.readyState==="ended")));
  await switchTo("听写测试");
  await p.waitForTimeout(450);
  assert.equal(await field.inputValue(),saved);
  console.log("PASS group change: no commit, no stale text, old draft preserved");
  assert.deepEqual(errors,[]);
 }catch(e){await shot("failure");console.log("gate",await p.locator("#result").textContent(),errors);throw e;}
 finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
