const {chromium}=require("playwright");
const assert=require("node:assert/strict");
const base=process.argv[2];
(async()=>{
 const browser=await chromium.launch({executablePath:process.env.CHROME_PATH,args:["--use-fake-device-for-media-stream","--use-fake-ui-for-media-stream"]});
 const {fakeInput,speak}=require("./voice_input.cjs");
 try{
  for(const [view,selector] of Object.entries({collab:"#group-collaboration-dialog:modal",kb:"#inspector-tab-knowledge[aria-selected=true]",
      workstation:"#workstation-overview",preview:"[data-voice-preview]",link:"a.voice-link"})){
    const p=await browser.newPage({viewport:{width:1440,height:900}});
    await p.route("**/*",r=>r.request().url().startsWith(base)?r.continue():r.abort());
    await p.addInitScript(()=>window.open=()=>null);
    p.on("pageerror",e=>{throw e;});
    await fakeInput(p);
    p.on("websocket",ws=>ws.on("framereceived",({payload})=>{
      if(ws.url().includes("/voice/session")){
        const {type,view,text}=JSON.parse(payload);
        console.log(type,view??"",text??"");
      }
    }));
    await p.goto(base);
    const ack=new Promise(resolve=>p.on("websocket",ws=>ws.on("framereceived",({payload})=>{
      if(ws.url().includes("/voice/session")&&JSON.parse(payload).type==="turn")resolve();
    })));
    await speak(p);
    const target=p.locator(selector);
    await target.waitFor({timeout:16000});
    if(view==="link")assert.equal(await target.getAttribute("rel"),"noopener noreferrer");
    await Promise.race([ack,p.waitForTimeout(12000).then(()=>{throw Error("missing action result "+view);})]);
    await p.close();
    await new Promise(resolve=>setTimeout(resolve,350));
    console.log("PASS",view);
  }
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
