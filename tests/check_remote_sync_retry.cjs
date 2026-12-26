// Run against an isolated, seeded workbench. All transient failures are synthetic.
const {chromium}=require("playwright"),assert=require("node:assert/strict"),path=require("node:path");
const [base,out]=process.argv.slice(2);
(async()=>{
 const browser=await chromium.launch({executablePath:process.env.CHROME_PATH});
 try{
  const page=await browser.newPage({viewport:{width:390,height:844},isMobile:true,hasTouch:true});
  page.setDefaultTimeout(17000);
  const errors=[];
  page.on("pageerror",e=>errors.push(e.message));
  let phase="start",state=0,chat=0;
  await page.addInitScript(require("./workbench_events.cjs"));
  await page.addInitScript(()=>{
    window.warnings=[];
    new MutationObserver(()=>{
      const node=document.querySelector("#connection-error:not([hidden]),.chat-sync-bar[role=alert],#connection-retry:not([hidden])");
      if(node)window.warnings.push(node.innerText||node.textContent);
    }).observe(document,{subtree:true,childList:true,attributes:true});
  });
  await page.route("**/*",r=>{
    const url=new URL(r.request().url()),p=url.pathname;
    if(url.origin!==base)return r.abort();
    if(p==="/outer")return r.fulfill({contentType:"text/html",body:'<meta name="viewport" content="width=device-width,initial-scale=1"><style>body{margin:0}iframe{position:fixed;inset:0;border:0;width:100%;height:100%}</style><iframe src="/portal/app"></iframe>'});
    if(p==="/portal/app")return r.fulfill({contentType:"text/html",path:path.join(out,"candidate/wwwroot/index.html")});
    if(p.startsWith("/api/quota/")||p==="/api/updates")return r.fulfill({json:{supported:false}});
    if(r.request().method()==="GET"){
      if(p==="/api/state" && ((phase==="start"&&++state<=2)||phase==="down"))return r.fulfill({status:state===1?502:503,body:""});
      if(/^\/api\/topics\/[^/]+\/chat$/.test(p)){
        if(phase==="business")return r.fulfill({status:403,json:{error:"无权查看此话题"}});
        if(phase==="manual")return r.fulfill({status:409,json:{error:"请先选择话题"}});
        if((phase==="start"&&++chat<=2)||phase==="down")return r.fulfill({status:503,contentType:"text/html",body:"<html>offline</html>"});
      }
    }
    return r.continue();
  });
  await page.goto(base+"/outer");
  const p=page.frames()[1],el=s=>p.locator(s);
  const shot=async name=>{
    for(const color of ["dark","light"]){
      await page.emulateMedia({colorScheme:color});
      await el("html[data-theme="+color+"]").waitFor({state:"attached"});
      await page.screenshot({path:path.join(out,"sync-"+name+"-"+color+".png")});
    }
  };
  const notify=()=>p.evaluate(()=>window.fixtureRefresh());
  await el("body:not([data-starting]) #connection[data-state=online]").waitFor({state:"attached",timeout:30000});
  await el("#group-chat-input").waitFor();
  assert(state>=3&&chat>=3);
  assert.deepEqual(await p.evaluate(()=>window.warnings),[]);
  console.log("PASS transient",state,chat);
  await el("#group-chat-input").fill("保留草稿");
  phase="down";await notify();
  await el(".chat-sync-bar[role=status]").waitFor();
  await shot("pending");
  await el("#connection-retry").waitFor();
  const retry=el(".chat-sync-bar button");
  await retry.waitFor();
  await shot("retry");
  assert(await el("#connection-error").isHidden());
  await retry.click();
  await p.getByText("暂时无法同步",{exact:false}).waitFor({timeout:2000});
  phase="manual";await retry.click();await p.getByText("请先选择话题",{exact:false}).waitFor({timeout:2000});
  phase="business";await notify();await p.getByText("无权查看此话题",{exact:false}).waitFor({timeout:2000});
  phase="up";await notify();
  await el("#connection-retry").waitFor({state:"hidden"});
  await el(".chat-sync-bar").waitFor({state:"hidden"});
  assert.equal(await el("#group-chat-input").inputValue(),"保留草稿");
  await shot("restored");
  assert.deepEqual(errors,[]);
  console.log("PASS persistent errors, manual retry, API errors, recovery, draft");
 }finally{await browser.close()}
})().catch(e=>{console.error(e);process.exitCode=1});
