const {chromium}=require("playwright");
const assert=require("node:assert/strict");
const base=process.argv[2];
(async()=>{
 const browser=await chromium.launch({executablePath:process.env.CHROME_PATH,args:["--use-fake-device-for-media-stream","--use-fake-ui-for-media-stream"]});
 const lines=require("node:readline").createInterface({input:process.stdin})[Symbol.asyncIterator]();
 try{
  for(const [view,selector] of Object.entries({collab:"#group-collaboration-dialog:modal",kb:"#inspector-tab-knowledge[aria-selected=true]",
      workstation:"#workstation-overview",preview:"[data-voice-preview]",link:"a.voice-link"})){
    const p=await browser.newPage({viewport:{width:1440,height:900}});
    await p.route("**/*",r=>r.request().url().startsWith(base)?r.continue():r.abort());
    await p.addInitScript(()=>window.open=()=>null);
    p.on("pageerror",e=>{throw e;});
    await p.goto(base);
    await p.locator(".voice-toggle").click();
    assert.equal((await lines.next()).value,view);
    const target=p.locator(selector);
    await target.waitFor({timeout:6000});
    if(view==="link")assert.equal(await target.getAttribute("rel"),"noopener noreferrer");
    await p.close();
    await new Promise(resolve=>setTimeout(resolve,350));
    console.log("ok");
  }
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
