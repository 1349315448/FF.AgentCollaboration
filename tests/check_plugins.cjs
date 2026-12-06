const assert=require("node:assert/strict");
const path=require("node:path");
const {chromium}=require("playwright");
const [base,fixture,output]=process.argv.slice(2);
const button=(scope,name)=>scope.getByRole("button",{name,exact:true});

async function check() {
  const browser=await chromium.launch({executablePath:process.env.CHROME_PATH,headless:true,args:["--disable-gpu"]});
  try {
    for(const [width,height] of [[1280,800],[390,844],[375,667]]) {
      const page=await browser.newPage({viewport:{width,height},hasTouch:width<600});
      const faults=[];
      page.on("pageerror",error=>faults.push(error.message));
      await page.route(/\/api\/quota\//,route=>route.fulfill({json:{supported:false}}));
      await page.goto(base);
      await page.locator("#connection[data-state=online]").waitFor();
      if(width<600) await button(page.locator(".mobile-navigation"),"设置").click();
      else await page.locator("#open-settings").click();
      await page.getByRole("button",{name:/插件管理/}).click();
      const panel=page.locator(".plugin-settings:visible");
      await panel.getByLabel("选择插件 ZIP").setInputFiles(fixture);
      const dialog=page.locator(".plugin-dialog[open]");
      await dialog.getByRole("heading",{name:/预览/}).waitFor();
      assert.equal(await dialog.getByLabel("导入方式").inputValue(),"platform");
      assert.match(await dialog.innerText(),/plugin-fixture-mcp/);
      assert.match(await dialog.innerText(),/SIGN_CERT/);
      await dialog.getByLabel("导入方式").selectOption("project");
      assert.notEqual(await dialog.getByLabel("启用项目").inputValue(),"");
      await dialog.getByText("MCP 窗口授权").waitFor();
      assert.ok(await dialog.evaluate(element=>{
        const rect=element.getBoundingClientRect();
        const content=element.querySelector(".plugin-dialog-content");
        const footer=element.querySelector(".plugin-dialog-actions").getBoundingClientRect();
        return rect.left>=0 && rect.right<=innerWidth+1 && content.scrollWidth<=content.clientWidth+1 &&
          footer.bottom<=innerHeight && document.documentElement.scrollWidth<=innerWidth;
      }));
      await page.screenshot({path:path.join(output,width+"x"+height+"-插件预览.png")});
      await dialog.getByLabel("导入方式").selectOption("platform");
      if(width===1280) {
        await button(dialog,"安装到平台").click();
        await dialog.waitFor({state:"detached"});
        await panel.getByText("联调插件",{exact:true}).waitFor();
        assert.match(await panel.innerText(),/仅安装/);
        await button(panel,"配置").click();
        await dialog.getByLabel("在此项目启用").check();
        await dialog.getByLabel("TARGET_REPO",{exact:false}).fill("desktop/browser");
        await button(dialog,"保存配置").click();
        await dialog.waitFor({state:"detached"});
        await panel.getByText(/就绪/).first().waitFor();
      } else {
        await button(dialog,"取消").click();
        await dialog.waitFor({state:"detached"});
        await panel.waitFor();
      }
      assert.deepEqual(faults,[]);
      console.log("PASS plugin modal and no horizontal overflow",width,height);
      await page.close();
    }
  } finally { await browser.close(); }
}

check().catch(error=>{console.error(error);process.exitCode=1;});
