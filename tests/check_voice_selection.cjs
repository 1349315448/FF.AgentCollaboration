const {chromium}=require("playwright");
const {fakeInput,speak}=require("./voice_input.cjs");
const assert=require("node:assert/strict");
const base=process.argv[2];
(async()=>{
 const browser=await chromium.launch({executablePath:process.env.CHROME_PATH,
   args:["--use-fake-device-for-media-stream","--use-fake-ui-for-media-stream"]});
 try{
  for(const width of [390,1440,1040]){
    const p=await browser.newPage({viewport:{width,height:844},hasTouch:width===390});
    const events=[],errors=[];
    let posts=0,audio=0;
    await fakeInput(p);
    p.on("pageerror",e=>errors.push(e.message));
    p.on("request",r=>{if(r.method()==="POST"&&r.url().endsWith("/chat"))posts++;});
    p.on("websocket",ws=>{if(ws.url().includes("/voice/"))ws.on("framesent",f=>{
      const m=JSON.parse(f.payload);
      if(m.type==="audio")audio++;else events.push(m.type);
    });});
    await p.goto(base);
    const field=p.locator("#group-chat-input");
    const opts=p.locator(".voice-options button");
    const chip=p.locator(".chat-chips .chat-chip");
    await p.locator(".voice-command").waitFor();
    await field.fill("原组草稿");
    await p.locator(".chat-composer:has(#group-chat-input) input[type=file]").first()
      .setInputFiles({name:"retain.txt",mimeType:"text/plain",buffer:Buffer.from("local")});
    await chip.first().waitFor();
    await speak(p);
    await opts.nth(1).waitFor({timeout:14000});
    const labels=await opts.allTextContents();
    assert.equal(labels.length,2);
    await p.waitForTimeout(800);
    if(width===1040){
      const stale=await opts.first().elementHandle();
      await p.evaluate(()=>window.framesLeft=9);
      await opts.first().waitFor({state:"detached",timeout:6500});
      await stale.evaluate(el=>el.click());
      await p.keyboard.press("Escape");
      await p.waitForTimeout(1650);
      assert(!events.includes("choose"));
      assert.equal(events.filter(e=>e==="commit").length,2);
      assert.equal(await field.inputValue(),"原组草稿");
      assert.equal(await chip.count(),1);
    }else{
      const before=audio;
      await p.evaluate(()=>window.framesLeft=120);
      for(let n=0;n<60&&audio===before;n++)await p.waitForTimeout(50);
      assert(audio>before);
      const selected=opts.filter({hasText:"目标小组"});
      if(width===390)await selected.tap();
      else{await selected.focus();await p.keyboard.press("Enter");}
      for(let n=0;n<115 && await field.inputValue()!=="@小林 查回执，先别改";n++)await p.waitForTimeout(100);
      assert.equal(await field.inputValue(),"@小林 查回执，先别改",events.join(","));
      await p.evaluate(()=>window.framesLeft=0);
      await p.waitForTimeout(1250);
      assert.deepEqual(events.slice(-3),["discard","choose","composed"]);
      assert.equal(events.filter(e=>e==="commit").length,1);
      assert.equal(await chip.count(),0);
      assert.equal(await field.evaluate(el=>document.activeElement===el),true);
      await p.keyboard.press("Escape");
    }
    assert.equal(posts,0);
    assert.deepEqual(errors,[]);
    console.log("PASS",width,events.join(" / "));
    await p.close();
  }
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
