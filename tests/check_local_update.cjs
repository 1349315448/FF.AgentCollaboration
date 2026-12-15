const { chromium }=require("playwright");
const assert=require("node:assert/strict");
const [url,file]=process.argv.slice(2);
(async()=>{
  const browser=await chromium.launch({channel:"msedge",headless:true});
  try {
    const page=await browser.newPage({viewport:{width:1280,height:820}});
    const errors=[];
    page.on("pageerror",e=>errors.push(e.message));
    await page.goto(url,{waitUntil:"domcontentloaded"});
    await page.locator(".platform-version:visible").first().click();
    const dialog=page.locator(".platform-update-dialog[open]");
    const input=dialog.locator("input[type=file]");
    await input.setInputFiles({name:"wrong.zip",mimeType:"application/zip",buffer:Buffer.from("bad")});
    await dialog.getByText(/未找到离线签名/).waitFor();
    await input.setInputFiles(file);
    await dialog.getByText(/签名已验证/).waitFor();
    assert((await dialog.innerText()).includes("1.1.1"));
    if(process.env.FF_UPDATE_SHOT)await page.screenshot({path:process.env.FF_UPDATE_SHOT});
    const discarded=page.waitForResponse(r=>r.url().endsWith("/local/discard"));
    await dialog.getByRole("button",{name:"取消",exact:true}).click();
    assert.equal((await discarded).status(),204);
    assert.deepEqual(errors,[]);
    console.log("PASS offline picker, invalid archive, signed preview, discard");
  } finally {await browser.close()}
})().catch(e=>{console.error(e);process.exitCode=1})
