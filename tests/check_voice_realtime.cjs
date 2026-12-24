// Run through check_voice_actions.py against a temporary workbench + pinned mock only.
const {chromium}=require("playwright");
const {fakeInput,speak}=require("./voice_input.cjs");
const assert=require("node:assert/strict");
const [base,out]=process.argv.slice(2);
require("fs").mkdirSync(out,{recursive:true});
(async()=>{
 const browser=await chromium.launch({executablePath:process.env.CHROME_PATH,
   args:["--use-fake-device-for-media-stream","--use-fake-ui-for-media-stream"]});
 try{
  for(const [scenario,expected] of Object.entries({
    replace:"@小李 先不发布",append:"@小林 先核对三项，先不发布",negative:"",number:"",mute:"",pulse:"@小林 先核对三项"
  })){
    const p=await browser.newPage({viewport:{width:390,height:844},hasTouch:true,isMobile:true});
    const sent=[],events=[],errors=[];
    let posts=0;
    await fakeInput(p);
    p.on("pageerror",e=>errors.push(e.message));
    p.on("websocket",ws=>{
      if(!ws.url().includes("/voice/"))return;
      ws.on("framesent",f=>sent.push(JSON.parse(f.payload).type));
      ws.on("framereceived",f=>events.push(JSON.parse(f.payload)));
    });
    await p.route("**/*",r=>{
      const q=r.request();
      if(q.method()==="POST"&&q.url().endsWith("/chat"))posts++;
      return q.url().startsWith(base)?r.continue():r.abort();
    });
    const until=async fn=>{
      for(let i=0;i<150;i++){if(await fn())return;await p.waitForTimeout(70);}
      throw Error(scenario+" "+fn+" "+events.map(m=>m.type));
    };
    await p.goto(base);
    const field=p.locator("#group-chat-input");
    await speak(p);
    await until(()=>events.some(m=>m.type==="partial"));
    assert(!sent.includes("commit"));
    if(scenario==="append"){
      await p.waitForTimeout(860);
      await p.evaluate(()=>window.framesLeft=8);
      assert(!sent.includes("commit"));
    }
    await until(()=>sent.includes("commit"));
    await p.waitForTimeout(450);
    assert(await p.evaluate(()=>window.tracks.at(-1).enabled));
    const frames=sent.length;
    if(scenario==="pulse"){
      await p.evaluate(()=>window.framesLeft=1);
      await until(()=>events.some(m=>m.type==="compose"&&m.seq===1));
    }else if(scenario==="mute"){
      await p.getByRole("button",{name:"静音",exact:true}).click();
      assert(!await p.evaluate(()=>window.tracks.at(-1).enabled));
    }else{
      await p.evaluate(()=>window.framesLeft=14);
      await until(()=>sent.slice(frames).filter(e=>e==="audio").length>=14);
      await until(()=>events.some(m=>m.seq===2&&["compose","turn"].includes(m.type)));
    }
    await p.waitForTimeout(scenario==="mute"?3500:1850);
    const pulse=scenario==="pulse";
    assert.equal(sent.filter(x=>x==="interrupt").length,pulse?0:1);
    assert.equal(sent.filter(x=>x==="commit").length,pulse||scenario==="mute"?1:2);
    if(!pulse)assert(!events.some(e=>e.type==="compose"&&e.seq===1));
    assert.equal(await field.inputValue(),expected,scenario);
    if(!expected&&scenario!=="mute")assert(events.some(m=>m.preview&&!m.ticket));
    assert.equal(posts,0);assert.deepEqual(errors,[]);
    await p.screenshot({path:out+"/"+scenario+".png"});
    await p.keyboard.press("Escape");
    await p.close();
    console.log("PASS",scenario,"during 3200ms wait, no stale compose or post");
  }
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
