// Arguments: isolated workbench URL and an optional screenshot directory.
const {chromium}=require("playwright"), assert=require("node:assert/strict"), path=require("node:path");
const [base,out=__dirname]=process.argv.slice(2);
(async()=>{
 const browser=await chromium.launch({executablePath:process.env.CHROME_PATH});
 try{
 for(const [width,height] of [[1440,900],[1040,800],[390,844]]){
  const page=await browser.newPage({viewport:{width,height},hasTouch:width<768});
  await page.addInitScript(require("./workbench_events.cjs"));
  await page.addInitScript(()=>{
    let copied;
    Object.defineProperty(navigator,"clipboard",{value:{writeText:async text=>{copied=text},readText:async()=>copied}});
  });
  const errors=[];
  page.on("pageerror",error=>errors.push(error.message));
  page.setDefaultTimeout(8000);
  let fail=true,empty=true,issued=0;
  const devices=[{id:"mobile",name:"随身手机",online:true,kind:"phone",transport:"webrtc"},
    {id:"desktop",name:"办公室电脑",online:false,kind:"computer",lastActive:"2026-12-21T11:25:36Z"}];
  const code="T3ST-1234-5678-9ABC-DEFG";
  await page.route("**/*",route=>{
    const req=route.request(),url=new URL(req.url()),p=url.pathname;
    if(url.origin!==base)return route.abort();
    if(p==="/api/access/privacy"&&req.method()==="GET")return route.fulfill({json:{configured:false,locked:false,remote:false,others:0}});
    if(p==="/api/access/privacy/code")return route.fulfill({status:204});
    if(p==="/api/access/devices/key"){
      issued++;
      return route.fulfill({json:{code,portal:"https://fixture.invalid/portal",expiresAt:"2026-12-22T05:59:00Z",format:"ffkey-v1"}});
    }
    if(p==="/api/access/devices"){
      if(fail)return route.fulfill({status:503});
      return route.fulfill({json:{devices:empty?[]:devices}});
    }
    if(p.startsWith("/api/access/devices/"))return route.abort();
    if(p==="/api/updates"||p.startsWith("/api/quota/"))return route.fulfill({json:{supported:false}});
    return route.continue();
  });
  const el=s=>page.locator(s), box=el(".remote-device-settings");
  const btn=name=>box.getByRole("button",{name,exact:true});
  async function shot(name){
    for(const color of ["dark","light"]){
      await page.emulateMedia({colorScheme:color});
      await el("html[data-theme="+color+"]").waitFor({state:"attached"});
      assert.deepEqual(await page.evaluate(()=>[document.documentElement,...document.querySelectorAll(".remote-device-settings,.remote-device-settings .ui-card,.remote-device-row,.settings-scroll,.remote-device-key")].filter(e=>e.scrollWidth>e.clientWidth+1).map(e=>e.className)),[]);
      await page.screenshot({path:path.join(out,width+"-"+name+"-"+color+".png")});
    }
  }
  try{
    await page.goto(base);
    await el("#connection[data-state=online]").waitFor();
    await page.waitForTimeout(350);
    if(width<768) await el(".mobile-navigation button").filter({hasText:"设置"}).click();
    else {
      await el("#open-settings").click();
      await el("#settings-category-general[aria-pressed=true]").waitFor();
    }
    await page.getByRole("button",{name:/^远程与设备/}).first().click();
    await btn("重试").waitFor();
    assert(await btn("生成一次性钥匙").isDisabled());
    fail=false;await btn("重试").click();
    await box.getByText("尚未绑定远程设备。").waitFor();
    await shot("empty");
    await box.locator("input[type=password]").fill("123456");
    await btn("保存锁屏码").click();
    empty=false;await page.evaluate(()=>window.fixtureRefresh());
    await box.getByText("随身手机").waitFor();
    assert(await btn("断开").last().isDisabled());assert(await btn("断开").first().isEnabled());
    await btn("吊销").first().click();
    await btn("确认吊销").waitFor();
    await shot("devices");
    await btn("取消").click();await btn("生成一次性钥匙").click();
    const qr=box.locator("img");
    await qr.waitFor();
    await qr.evaluate(e=>e.decode());
    assert.equal(await qr.evaluate(e=>getComputedStyle(e).backgroundColor),"rgb(255, 255, 255)");
    const [download]=await Promise.all([page.waitForEvent("download"),btn("导出 .ffkey").click()]);
    assert.equal(download.suggestedFilename(),"workbench.ffkey");
    assert.equal(require("node:fs").readFileSync(await download.path(),"utf8"),
      JSON.stringify({code,portal:"https://fixture.invalid/portal",expiresAt:"2026-12-22T05:59:00Z",format:"ffkey-v1"}));
    await box.getByText("已触发下载 workbench.ffkey").waitFor();
    await btn("复制配对码").click();
    await box.getByText("配对码已复制").waitFor();
    assert.equal(await page.evaluate(()=>navigator.clipboard.readText()),code);
    assert.equal(await box.locator("input:user-invalid").count(),0);
    await shot("pair");
    if(width>768){await el("#settings-wide").click();await shot("wide")}
    assert.equal(issued,1);assert.deepEqual(errors,[]);
    console.log("PASS devices",width);
  } catch(err){console.log(width,errors);await page.screenshot({path:path.join(out,"device-debug.png")});throw err}
  await page.close();
 }
 }finally{await browser.close()}
})().catch(e=>{console.error(e);process.exitCode=1});
