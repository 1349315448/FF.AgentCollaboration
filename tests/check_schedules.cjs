const assert=require("node:assert/strict");
const path=require("node:path");
const {chromium}=require("playwright");

const [base,topic,project,screenshots,confirmation]=process.argv.slice(2);

async function verify() {
  const browser=await chromium.launch({executablePath:process.env.CHROME_PATH});
  try {
    for (const [width,height] of [[1280,800],[390,844],[375,667]]) {
      const page=await browser.newPage({viewport:{width,height},hasTouch:width<500,reducedMotion:"reduce",
        colorScheme:width===390?"light":"dark"});
      page.setDefaultTimeout(9000);
      const errors=[];
      page.on("pageerror",error=>errors.push(error.message));
      await page.addInitScript(({project,topic})=>{
        localStorage.setItem("lx.agent.workbench.selectedTopic."+project.toLowerCase().replaceAll("/","\\"),topic);
      },{project,topic});
      await page.goto(base,{waitUntil:"domcontentloaded"});
      const head=page.locator("#group-chat .chat-header");
      const launch=head.getByRole("button",{name:"定时任务 2",exact:true});
      await launch.waitFor();
      assert.equal(await head.evaluate(element=>element.scrollWidth<=element.clientWidth+1),true);
      const card=page.locator(`[data-message="${confirmation}"] .chat-confirmation`);
      await card.getByRole("button",{name:"确认创建"}).waitFor();
      if (width===375) {
        await card.getByRole("button",{name:"确认创建"}).click();
        await card.getByText("定时任务已创建",{exact:true}).waitFor();
        await head.getByRole("button",{name:"定时任务 3",exact:true}).click();
      } else await launch.click();
      const modal=page.getByRole("dialog",{name:"定时任务",exact:true});
      const row=modal.getByRole("article",{name:"每周巡检"});
      const toggle=row.getByRole("switch");
      await toggle.waitFor();
      assert.equal(await toggle.isChecked(),true);
      assert.equal(await modal.evaluate(element=>{
        const box=element.getBoundingClientRect();
        return box.left>=0 && box.right<=innerWidth && box.top>=0 && box.bottom<=innerHeight &&
          element.scrollWidth<=element.clientWidth+1 &&
          [...element.querySelectorAll(".schedule-item,.schedule-item-main,.schedule-actions")].every(
            item=>item.scrollWidth<=item.clientWidth+1);
      }),true);
      await page.screenshot({path:path.join(screenshots,`${width}x${height}-定时任务.png`)});
      if (width===1280) {
        await toggle.click();
        await row.getByText("已暂停",{exact:true}).waitFor();
        assert.equal(await toggle.isChecked(),false);
        await toggle.click();
        await row.getByText("启用中",{exact:true}).waitFor();
        assert.equal(await toggle.isChecked(),true);
        await row.getByRole("button",{name:"立即触发一次"}).click();
        await modal.getByRole("status").filter({hasText:"目标 Agent 离线，已跳过"}).waitFor();
      }
      await modal.getByRole("button",{name:"关闭定时任务"}).click();
      await modal.waitFor({state:"hidden"});
      assert.deepEqual(errors,[]);
      await page.close();
    }
  } finally { await browser.close(); }
  console.log("PASS Edge desktop and two mobile viewports; real card confirmation, switch and trigger");
}
verify().catch(error=>{console.error(error);process.exitCode=1;});
