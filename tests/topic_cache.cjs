const {chromium}=require("playwright");
const assert=require("node:assert/strict"),path=require("node:path");
const [base,out,w,colorScheme,topic,expected]=process.argv.slice(2);
const width=+w, mobile=width===390;
(async()=>{
  const browser=await chromium.launch({executablePath:process.env.CHROME_PATH,args:["--disable-background-networking"]});
  try {
    const p=await browser.newPage({viewport:{width,height:mobile?844:900},hasTouch:mobile,colorScheme});
    const errors=[],writes=[];
    p.setDefaultTimeout(10000);
    p.on("pageerror",e=>errors.push(e.message));
    p.on("request",r=>{if (r.url().endsWith("/output-cache/clean")) writes.push(r.url());});
    await p.route("**/*",r=>new URL(r.request().url()).origin===base?r.continue():r.abort());
    await p.goto(base);
    await p.waitForSelector("#connection[data-state=online]");
    const click=locator=>mobile?locator.tap():locator.click();
    const shot=name=>p.screenshot({path:path.join(out,w+"-"+colorScheme+"-"+name+".png")});
    const d=p.locator("dialog.topic-cache[open]");
    const btn=name=>d.getByRole("button",{name,exact:true});
    try {
      await click(p.locator("#group-chat .row-actions-trigger:visible").first());
      await click(p.locator(".row-actions:popover-open").getByText("物理缓存清理"));
      await d.getByText("可清理 "+expected+" 个文件").waitFor();
      assert.ok((await d.locator("code").first().innerText()).includes(topic));
      await d.locator("select").selectOption("7");
      await d.getByText("可清理 "+expected+" 个文件").waitFor();
      await shot("preview");
      await click(d.locator("summary"));
      await d.locator(".dialog-body").evaluate(e=>{e.scrollTop=e.scrollHeight;});
      await p.waitForTimeout(200);
      const rect=await btn("清理缓存").boundingBox();
      const x=rect.x+rect.width/2,y=rect.y+rect.height/2;
      if (mobile) {
        await p.touchscreen.tap(x,y);
        await p.waitForTimeout(95);
        await p.touchscreen.tap(x,y);
      } else await p.mouse.dblclick(x,y,{delay:65});
      await p.waitForTimeout(510);
      assert.equal(writes.length,0);
      await d.getByRole("alert").waitFor();
      const second=await btn("确认删除").boundingBox();
      assert.ok(second.x+second.width<x);
      assert.ok(await d.evaluate(el=>[el,el.querySelector(".dialog-body")].every(e=>e.scrollWidth<=e.clientWidth+1)
        && el.querySelector("[role=alert]").getBoundingClientRect().bottom<innerHeight));
      await shot("confirm");
      await click(btn("确认删除"));
      await d.getByText("已清理 "+expected+" 个文件",{exact:false}).waitFor();
      assert.deepEqual(writes,[base+"/api/topics/"+topic+"/output-cache/clean"]);
      assert.deepEqual(errors,[]);
      await shot("result");
      console.log("PASS",w,colorScheme,"long list, double 0, explicit 1, files",expected);
    } catch(e) {
      await shot("failure");
      console.log(errors,await d.allTextContents());
      throw e;
    }
  } finally {await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
