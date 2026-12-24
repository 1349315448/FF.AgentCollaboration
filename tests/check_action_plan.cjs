const {chromium}=require("playwright"),assert=require("node:assert/strict"),fs=require("node:fs"),path=require("node:path");
const [base,out]=process.argv.slice(2);
(async()=>{
  assert.equal(new URL(base).hostname,"127.0.0.1");
  fs.mkdirSync(out,{recursive:true});
  const browser=await chromium.launch({executablePath:process.env.CHROME_PATH});
  try {
    const page=await browser.newPage({viewport:{width:390,height:844},hasTouch:true});
    const errors=[];
    page.on("pageerror",error=>errors.push(error.message));
    page.setDefaultTimeout(13000);
    await page.route("**/*",route=>{
      const url=new URL(route.request().url());
      if(url.origin!==base)return route.abort();
      if(url.pathname==="/api/updates"||url.pathname.startsWith("/api/quota/"))return route.fulfill({json:{supported:false}});
      return route.continue();
    });
    const card=page.locator(".chat-confirmation").filter({has:page.locator(".flow-track")}).last();
    const button=name=>card.getByRole("button",{name,exact:true});
    async function shot(name){
      await card.scrollIntoViewIfNeeded();
      const box=await card.boundingBox();
      if(name.startsWith("390")||name==="running")assert(box.height<=140,JSON.stringify(box));
      assert(box.x>=0 && box.x+box.width<=page.viewportSize().width+1);
      assert(await card.evaluate(e=>e.scrollWidth<=e.clientWidth+1));
      await page.screenshot({path:path.join(out,name+".png")});
      console.log(name,box);
    }
    await page.goto(base);
    await card.waitFor();
    for(const width of [1440,390]){
      await page.setViewportSize({width,height:width===390?844:900});
      for(const colorScheme of ["dark","light"]){
        await page.emulateMedia({colorScheme});await page.waitForTimeout(380);
        await shot(width+"-"+colorScheme);
      }
    }
    assert.equal(await card.locator('[role=listitem]').count(),5);
    await button("仅允许本次").click();
    await card.locator('[data-phase="进行中"]').filter({hasText:'inspect'}).waitFor();
    await shot("running");
    assert((await card.boundingBox()).height<=110);
    assert.equal(await card.locator("button").count(),1);
    await card.locator(".flow-progress summary").click();
    assert(await card.getByText(/计划 SHA-256/).isVisible());
    await card.locator(".flow-progress summary").click();
    await button("终止").click();
    await card.locator('[role=status]',{hasText:"终止中"}).waitFor();
    await card.locator('[role=status]',{hasText:"已终止"}).waitFor();
    await shot("terminated");
    assert.equal(await card.locator("button,select").count(),0);
    assert.equal(await page.locator(".flow-track").count(),1);
    assert.deepEqual(errors,[]);
    console.log("PASS read-only ended card, mobile and desktop");
  }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
