const assert=require("node:assert/strict");
const path=require("node:path");
const {chromium}=require("playwright");

const [base,topic,project,output,...ids]=process.argv.slice(2);
const viewports=[[1280,800],[390,844],[375,667]];

async function main() {
  const browser=await chromium.launch({executablePath:process.env.CHROME_PATH});
  try {
    for (const [index,[width,height]] of viewports.entries()) {
      const page=await browser.newPage({viewport:{width,height},hasTouch:width<500,reducedMotion:"reduce",
        colorScheme:index===1?"light":"dark"});
      page.setDefaultTimeout(8500);
      const errors=[];
      page.on("pageerror",error=>errors.push(error.message));
      await page.addInitScript(({topic,project})=>{
        localStorage.setItem("lx.agent.workbench.selectedTopic."+project.toLowerCase().replaceAll("/","\\"),topic);
      },{topic,project});
      await page.goto(base,{waitUntil:"domcontentloaded"});
      const card=page.locator(`[data-message="${ids[index]}"] .chat-confirmation`);
      await card.waitFor();
      await card.scrollIntoViewIfNeeded();
      if (index===0) {
        await card.getByRole("button",{name:"确认安装"}).waitFor();
        const argv=await card.locator(".chat-plugin-commands pre").textContent();
        assert.deepEqual(JSON.parse(argv),["node","${pluginDir}/mcp/server.cjs","${env:TARGET_REPO}"]);
      } else {
        await card.getByText(index===1?"同时授予该窗口的密钥访问（盲用）权限":"同时删除插件数据目录",
          {exact:true}).waitFor();
      }
      assert.equal(await card.evaluate(element=>{
        const box=element.getBoundingClientRect();
        return box.left>=0 && box.right<=innerWidth && element.scrollWidth<=element.clientWidth+1 &&
          [...element.querySelectorAll("dl,dd,pre")].every(item=>item.scrollWidth<=item.clientWidth+1);
      }),true);
      const chat=page.locator("#group-chat");
      assert.doesNotMatch(await chat.innerText(),/"confirmationId"\s*:/);
      assert.deepEqual(errors,[]);
      await page.screenshot({path:path.join(output,`${width}x${height}-插件确认.png`)});
      await page.close();
    }
  } finally { await browser.close(); }
  console.log("PASS three viewports, verified argv preview and no raw receipt in group chat");
}
main().catch(error=>{console.error(error);process.exitCode=1;});
