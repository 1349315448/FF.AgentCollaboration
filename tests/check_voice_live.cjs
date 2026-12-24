const {chromium}=require("playwright");
const {fakeInput,speak}=require("./voice_input.cjs");
const assert=require("node:assert/strict");
const [base,out]=process.argv.slice(2);
require("fs").mkdirSync(out,{recursive:true});
(async()=>{
 const browser=await chromium.launch({executablePath:process.env.CHROME_PATH,args:["--use-fake-device-for-media-stream","--use-fake-ui-for-media-stream"]});
 try{
  for(const width of [390,1440]){
    const p=await browser.newPage({viewport:{width,height:844},colorScheme:width===390?"light":"dark"});
    p.setDefaultTimeout(22500);
    await fakeInput(p);
    await p.route("**/*",r=>r.request().url().startsWith(base)?r.continue():r.abort());
    let commits=0,posts=0,cards=0;
    const errors=[];
    p.on("pageerror",e=>errors.push(e.message));
    p.on("websocket",ws=>{if(ws.url().includes("/voice/"))ws.on("framesent",f=>{if(String(f.payload).includes('"commit"'))commits++;});});
    p.on("request",r=>{
      if(r.url().endsWith("/voice/confirm"))cards++;
      if(r.url().endsWith("/chat")&&r.method()==="POST")posts++;
    });
    await p.goto(base);
    const field=p.locator("#group-chat-input");
    const toggle=p.locator(".voice-toggle:visible");
    const wait=async fn=>{
      for(let n=0;n<160;n++){if(await p.evaluate(fn))return;await p.waitForTimeout(80);}
      throw Error(String(fn)+" "+await p.locator(".voice-island").allTextContents());
    };
    const off=async()=>{await wait(()=>window.tracks.every(t=>t.readyState==="ended"));await p.waitForTimeout(350);};
    try{
      await toggle.waitFor();
      await p.evaluate(()=>localStorage.setItem("ff.voiceAutoSend.v1","true"));
      await field.fill("之前旧文之后");
      await field.evaluate(e=>e.setSelectionRange(2,4));
      if(width===390)await p.getByLabel("更多消息工具").click();
      await toggle.hover();await p.mouse.down();
      await p.locator(width===390?".voice-inline-status":".voice-state").filter({hasText:"听写中"}).waitFor({state:"attached"});
      await p.evaluate(()=>window.framesLeft=12);
      await p.getByText("让全栈修",{exact:true}).waitFor();
      await p.screenshot({path:out+"/"+width+"-partial.png"});
      await p.waitForTimeout(450);
      await p.mouse.move(12,width===390?800:12);await p.mouse.up();
      await wait(()=>document.querySelector("#group-chat-input").value==="之前让全栈修登录，先别发布之后");
      await off();
      await p.locator(".chat-followup-bar button").filter({hasText:"撤销"}).click();
      assert.equal(await field.inputValue(),"之前旧文之后");
      await field.fill("");
      await speak(p);
      await p.locator(".voice-state").getByText("当前组一位成员（未保存正文，如需发消息请说明收件人和完整正文）",{exact:true}).waitFor();
      assert.equal(await p.evaluate(()=>window.beeps),1);
      await p.getByLabel("挂断",{exact:true}).click();
      await off();
      await speak(p);
      await wait(()=>document.activeElement.id==="group-chat-input" && document.activeElement.value.trim()==="@小林");
      await field.press("Enter");
      assert.equal(posts,0);
      await p.waitForTimeout(450);
      await p.evaluate(()=>window.framesLeft=9);
      await wait(()=>document.querySelector("#group-chat-input").value==="@小林 修登录，先别发布");
      await p.screenshot({path:out+"/"+width+"-draft.png"});
      await p.waitForTimeout(400);
      await p.evaluate(()=>window.framesLeft=9);
      await wait(()=>document.querySelector("#group-chat-input").value.endsWith(" 明天提交"));
      await p.waitForTimeout(3250);
      assert.equal(posts,0);
      assert.equal(cards,0);
      assert.equal(await p.locator(".voice-confirm,.voice-countdown").count(),0);
      await field.press("End");
      await field.pressSequentially("!");
      await off();
      const sent=p.waitForRequest(r=>r.method()==="POST"&&r.url().endsWith("/chat"));
      await field.press("Enter");
      const msg=(await sent).postDataJSON();
      assert.deepEqual(msg.targets,[msg.voiceTarget.id]);
      assert.equal(msg.text,"@小林 修登录，先别发布 明天提交!");
      await wait(()=>!document.querySelector("#group-chat-input").value);
      assert.equal(posts,1);
      assert.equal(commits,5);
      assert.deepEqual(errors,[]);
      console.log("PASS",width,"partial, final, undo, query, address, enter guard, continue, edit and explicit send");
    }finally{await p.screenshot({path:out+"/"+width+"-final.png"});await p.close();}
  }
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
