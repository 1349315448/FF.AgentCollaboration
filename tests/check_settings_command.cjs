// The real Portal iframe entry, backed only by a disposable loopback workbench.
const {chromium}=require("playwright");
const assert=require("node:assert/strict"),path=require("node:path");
const [base,out]=process.argv.slice(2);
assert.equal(new URL(base).hostname,"127.0.0.1");
assert.notEqual(new URL(base).port,"5186");

(async()=>{
  const browser=await chromium.launch({executablePath:process.env.CHROME_PATH});
  try {
    for(const width of [1440,1040,390]){
      const mobile=width<768;
      const page=await browser.newPage({viewport:{width,height:mobile?844:900},hasTouch:mobile,serviceWorkers:"block"});
      const errors=[];
      page.on("pageerror",e=>errors.push(e.message));
      page.setDefaultTimeout(10000);
      const html=await (await page.request.get(base)).text();
      await page.route("**/*",route=>{
        const url=new URL(route.request().url());
        if(url.origin!==base)return route.abort();
        switch(url.pathname){
          case "/parent":return route.fulfill({contentType:"text/html",body:'<iframe style="position:fixed;inset:0;width:100%;height:100%;border:none" src="/portal/app"></iframe>'});
          case "/portal/app":return route.fulfill({contentType:"text/html",body:html});
          case "/api/access/privacy":return route.fulfill({json:{remote:true,locked:false,configured:true,others:2}});
          case "/api/access/devices":return route.fulfill({json:{devices:[]}});
          case "/api/updates":return route.fulfill({json:{supported:false}});
          default:return route.continue();
        }
      });
      await page.goto(base+"/parent");
      const frame=page.frameLocator("iframe");
      const devices=frame.getByRole("button",{name:"另有 2 台设备"});
      await devices.waitFor();
      const click=target=>mobile?target.tap():target.click();
      if(!mobile){
        await click(frame.locator("#open-settings"));
        await frame.locator("#settings-category-general[aria-pressed=true]").waitFor();
        await click(frame.locator("#close-settings"));
        await frame.locator("#settings-dialog").waitFor({state:"hidden"});
      }
      for(const colorScheme of ["light","dark"]){
        await page.emulateMedia({colorScheme});
        await frame.locator("html[data-theme="+colorScheme+"]").waitFor({state:"attached"});
        await click(devices);
        const active=frame.locator(mobile?".mobile-settings:not([hidden])":"#settings-dialog[open]");
        await active.getByText("尚未绑定远程设备。",{exact:true}).waitFor();
        assert.equal(await active.count(),1);
        if(mobile)await active.getByRole("heading",{name:"远程与设备"}).waitFor();
        else await active.locator("#settings-category-devices[aria-pressed=true]").waitFor();
        await page.waitForTimeout(300);
        if(out)await page.screenshot({path:path.join(out,width+"-shortcut-"+colorScheme+".png")});
        if(mobile){
          await click(active.getByRole("button",{name:/返回设置/}));
          await click(frame.locator(".mobile-navigation button").filter({hasText:"群聊"}));
        } else await click(frame.locator("#close-settings"));
        await active.waitFor({state:"hidden"});
      }
      assert.deepEqual(errors,[]);
      console.log("PASS remote devices shortcut, close and reopen, light + dark",width);
      await page.close();
    }
  } finally {await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
