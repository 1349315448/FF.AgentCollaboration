const assert = require("node:assert/strict");
const path = require("node:path");
const {chromium} = require("playwright");
const [base,output] = process.argv.slice(2);
const button = (scope,name) => scope.getByRole("button",{name,exact:true});

(async () => {
  const browser = await chromium.launch({channel:"msedge",headless:true,args:["--disable-gpu"]});
  try {
    for(const [width,height] of [[1280,860],[390,844]]) {
      const page = await browser.newPage({viewport:{width,height},hasTouch:width<600});
      const errors = [];
      page.setDefaultTimeout(12000);
      page.on("pageerror", e => errors.push(e.message));
      await page.route(/\/api\/quota\//, route => route.fulfill({json:{supported:false}}));
      await page.goto(base,{waitUntil:"domcontentloaded"});
      await page.locator("#connection[data-state=online]").waitFor();
      if(width<600) await button(page.locator(".mobile-navigation"),"设置").click();
      else await page.locator("#open-settings").click();
      await page.getByRole("button",{name:/插件管理/}).click();
      const panel = page.locator(".plugin-settings:visible");
      const dialog = page.locator(".plugin-dialog[open]");
      await button(panel,"配置").click();
      const rows = dialog.locator(".plugin-profile");
      await dialog.getByText("新增配置").waitFor();
      assert.equal(await rows.count(),width<600 ? 3 : 2);
      assert.match(await rows.first().innerText(),/DB_SQLITE_TEST/);
      await button(dialog,"新增配置").click();
      const row = rows.last();
      await row.getByLabel("配置别名").fill(width<600 ? "临时连接" : "库_2");
      await row.getByLabel("连接串密钥").selectOption({label:"CUSTOM_2 · 本项目"});
      await row.getByLabel("数据库测试").check();
      for(const [driver,sample] of Object.entries({PGSQL:"PGSQL_DIAL_LAN、PGSQL_COLLECT_LAN",
          MSSQL:"MSSQL_FLOWER_TEST",MYSQL:"MYSQL_ORDERS_TEST",SQLITE:"SQLITE_DEMO_LOCAL"})) {
        await row.getByLabel("数据库类型").selectOption(driver);
        assert((await row.innerText()).includes(sample));
        assert((await row.getByLabel("连接串密钥").inputValue()).length===32);
        await row.evaluate(el=>el.scrollIntoView({block:"center",behavior:"instant"}));
        assert(await dialog.evaluate(el=>[el,el.querySelector(".plugin-dialog-content")].every(x=>x.scrollWidth<=x.clientWidth+1)));
        await page.screenshot({path:path.join(output,width+"-"+driver+".png")});
      }
      if(width<600) await button(row,"移除配置").click();
      assert.equal(await rows.count(),3);
      const response = page.waitForResponse(r=>r.url().endsWith("/bindings") && r.request().method()==="PUT");
      await button(dialog,"保存配置").click();
      assert.equal((await response).status(),200);
      await dialog.waitFor({state:"hidden"});
      assert.deepEqual(errors,[]);
      await page.close();
      console.log("PASS Edge",width,height,"4 driver hints, custom/legacy names, project save, no overflow");
    }
  } finally { await browser.close(); }
})().catch(e=>{console.error(e);process.exitCode=1;});
