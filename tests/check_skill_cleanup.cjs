const { chromium }=require("playwright");
const assert=require("node:assert/strict");
const path=require("node:path");
const out=process.env.QA_OUT;
(async()=>{
 const browser=await chromium.launch({executablePath:process.env.CHROME_PATH});
 try {
  for(const width of [1440,390]) {
   const page=await browser.newPage({viewport:{width,height:width===390?844:900},hasTouch:width===390});
   const errors=[];
   page.on("pageerror",e=>errors.push(e.message));
   page.setDefaultTimeout(12500);
   const shot=async name=>{if(out)await page.screenshot({path:path.join(out,width+"-"+name+".png")});};
   try {
    await page.goto(process.argv[2]);
    const fold=page.locator(".chat-fold button").last();
    for(const colorScheme of ["light","dark"]){
     await page.emulateMedia({colorScheme});
     await fold.waitFor();
     const rect=el=>el.evaluate(n=>{const r=n.getBoundingClientRect();return [r.left,r.right,n.scrollWidth-n.clientWidth,r.top+r.height/2];});
     const before=await rect(fold.locator(".fold-control")), time=await rect(fold.locator("time"));
     assert(before[0]-time[1]>=5 && time[2]<=1);
     await shot(colorScheme+"-fold");
     await fold.click();
     const close=page.locator("button.fold-control").last();
     await page.waitForTimeout(300);
     const after=await rect(close);
     console.log(width,colorScheme,before,time,after);
     assert(Math.abs(before[1]-after[1])<=2 && after[1]<=width && Math.abs(before[3]-after[3])<3);
     await shot(colorScheme+"-open");
     await close.click();
    }
    if(width===390 && !await page.locator("#open-settings").isVisible())
     await page.locator(".mobile-navigation button").filter({hasText:"设置"}).click();
    else await page.locator("#open-settings").click();
    await page.getByRole("button",{name:/^Skills 管理/}).first().click();
    await page.getByText("清理未使用引擎的托管技能",{exact:true}).click();
    await page.getByText("确认清理 3 个副本",{exact:true}).waitFor();
    for(const colorScheme of ["light","dark"]){
     await page.emulateMedia({colorScheme});
     await page.waitForTimeout(270);
     await shot(colorScheme+"-preview");
     assert(await page.locator(".catalog-main").last().evaluate(n=>n.scrollWidth<=n.clientWidth+1));
    }
    if(width===390){
     await page.getByText("确认清理 3 个副本",{exact:true}).click();
     await page.getByText("已清理 3 个托管副本",{exact:true}).waitFor();
    }
    assert.deepEqual(errors,[]);
   }catch(e){console.error((await page.locator("body").innerText()).slice(-520));await shot("error");throw e;}
   finally{await page.close();}
  }
 } finally {await browser.close();}
})().catch(err=>{console.error(err);process.exitCode=1;});
