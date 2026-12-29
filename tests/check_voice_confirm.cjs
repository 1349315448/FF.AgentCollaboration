const {chromium}=require("playwright");
const {fakeInput,speak,feedback}=require("./voice_input.cjs");
const assert=require("node:assert/strict");
const [base,out,other]=process.argv.slice(2);
require("fs").mkdirSync(out,{recursive:true});
(async()=>{
 const browser=await chromium.launch({executablePath:process.env.CHROME_PATH,
   args:["--use-fake-device-for-media-stream","--use-fake-ui-for-media-stream"]});
 try{
  for(const scenario of ["mobile","desktop","blur","cancel","edit","lost"]){
    const width=scenario==="mobile"?390:1440;
    const p=await browser.newPage({viewport:{width,height:844},hasTouch:width===390});
    const sent=[],writes=[],errors=[];
    p.on("pageerror",e=>errors.push(e.message));
    p.on("websocket",ws=>{if(ws.url().includes("/voice/"))ws.on("framesent",f=>{
      const m=JSON.parse(f.payload);
      if(m.type!=="audio")sent.push(m);
    });});
    await p.route("**/*",r=>{
      const q=r.request();
      if(!q.url().startsWith(base))return r.abort();
      if(q.method()==="POST"&&q.url().endsWith("/chat")){
        writes.push(q.postDataJSON());
        if(scenario==="lost")return r.abort();
      }
      return r.continue();
    });
    await fakeInput(p);
    p.setDefaultTimeout(15000);
    const field=p.locator("#group-chat-input");
    const next=async()=>{await p.waitForTimeout(850);await p.evaluate(()=>window.framesLeft=9);};
    const until=async fn=>{
      for(let i=0;i<125;i++){if(await fn())return;await p.waitForTimeout(100);}
      throw Error(scenario+" "+fn+" "+JSON.stringify(sent.map(m=>m.type))+" "+await p.locator(".voice-island").allTextContents());
    };
    await p.goto(base);
    await speak(p);
    const success=["mobile","desktop"].includes(scenario);
    if(success){
      const options=p.locator(".voice-options button");
      await options.nth(1).waitFor();
      const labels=await options.allTextContents();
      console.log("ordered options",labels);
      await p.getByLabel("指令步骤").click();
      assert.deepEqual(await p.locator(".voice-plan>div").allTextContents(),["1 · 选择收件人"]);
      assert.equal(await p.locator(".voice-pending").count(),0);
      await p.getByLabel("指令步骤").click();
      await next();
    }
    await until(()=>sent.some(m=>m.type==="composed"&&m.ticket));
    const receipt=sent.find(m=>m.type==="composed");
    assert.equal(receipt.data,other);
    assert.equal(await field.inputValue(),success?"@小林 查回执，先别改":"@小齐 请检查");
    assert.equal(writes.length,0);
    await feedback(p,"说「确认发送」或继续修改");
    assert.equal(await p.locator(".voice-pending").count(),0);
    assert(!((await p.locator(".voice-panel").innerText()).includes("下一步")));
    if(success)await p.screenshot({path:out+"/"+width+"-confirm.png"});
    if(scenario==="blur")await field.evaluate(f=>f.blur());
    else if(scenario==="edit")await field.pressSequentially("!");
    else if(scenario==="cancel"){
      await p.getByLabel("指令步骤").click();
      await p.getByText("移除待办并结束指令").click();
    }else await next();
    if(scenario==="blur"||scenario==="edit"){
      await until(()=>sent.some(m=>m.type==="changed"));
      await field.focus();
      assert(await p.evaluate(()=>window.tracks.some(t=>t.readyState==="live")));
      assert.equal(writes.length,0);
      await p.keyboard.press("Escape");
    }
    if(!success)await until(()=>p.evaluate(()=>window.tracks.every(t=>t.readyState==="ended")));
    if(success){
      await until(async()=>!(await field.inputValue()));
      assert.equal(writes.length,1);
      const m=writes[0];
      assert.equal(m.text,"@小林 查回执，先别改");
      assert.deepEqual(m.targets,[m.voiceTarget.id]);
      assert.equal(m.voiceTarget.topicId,other);
      assert(m.requestId);
      await until(()=>sent.some(x=>x.type==="submitted"&&x.data===m.requestId));
      const listening=()=>p.getByText("聆听中",{exact:true}).waitFor();
      await listening();
      await next();
      await feedback(p,"没有待确认的草稿");
      assert.equal(writes.length,1);
      await next();
      await until(()=>sent.filter(m=>m.type==="composed"&&m.ticket).length===2);
      assert.notEqual(sent.filter(m=>m.type==="composed")[1].ticket,receipt.ticket);
      assert.equal(await field.inputValue(),"@小齐 另查一项");
      await next();
      await until(()=>writes.length===2);
      await listening();
      assert.notEqual(writes[1].requestId,m.requestId);
      assert.notEqual(writes[1].voiceTarget.id,m.voiceTarget.id);
      assert(await p.evaluate(()=>window.tracks.length===1 && window.tracks[0].readyState==="live"));
      await p.keyboard.press("Escape");
    }else{
      await p.waitForTimeout(600);
      assert.equal(writes.length,scenario==="lost"?1:0);
      assert((await field.inputValue()).includes("请检查"));
    }
    assert.deepEqual(errors,[]);
    console.log("PASS",scenario,sent.map(m=>m.type),writes.length);
    await p.close();
  }
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
