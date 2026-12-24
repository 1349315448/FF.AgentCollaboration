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
    p.setDefaultTimeout(11000);
    await fakeInput(p);
    await p.route("**/*",r=>r.request().url().startsWith(base)?r.continue():r.abort());
    let commits=0,posts=0;
    p.on("websocket",ws=>ws.on("framesent",f=>{if(String(f.payload).includes('"commit"'))commits++;}));
    p.on("request",r=>{if(r.url().endsWith("/voice/confirm"))posts++;});
    await p.goto(base);
    const card=p.locator(".voice-confirm");
    await speak(p);
    await p.getByText("当前组一位成员",{exact:true}).waitFor();
    await p.waitForTimeout(500);
    assert.equal(await p.evaluate(()=>window.beeps),1);
    await p.screenshot({path:out+"/"+width+"-result.png"});
    await p.getByLabel("挂断",{exact:true}).click();
    await p.waitForTimeout(450);
    await speak(p);
    await card.waitFor();
    assert.equal(await p.evaluate(()=>window.tracks.every(t=>t.readyState==="ended")),true);
    await card.getByText("取消").click();
    await speak(p);
    await card.getByLabel("展开全文").click();
    await card.getByLabel("收起全文").click();
    await p.screenshot({path:out+"/"+width+"-draft.png"});
    await card.locator(".voice-send").click();
    await card.waitFor({state:"hidden"});
    await p.evaluate(()=>localStorage.setItem("ff.voiceAutoSend.v1","true"));
    await speak(p);
    await p.locator(".voice-countdown").waitFor();
    await p.keyboard.press("Escape");
    await p.waitForTimeout(3200);
    assert.equal(posts,1);assert.equal(commits,4);
    assert(await p.evaluate(()=>window.tracks.every(t=>t.readyState==="ended")));
    console.log("PASS",width,"VAD, query chime, release, cancel, long draft, single send, countdown withdrawal");
    await p.close();
  }
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
