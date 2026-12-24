const {chromium}=require("playwright");
const path=require("node:path");
const fs=require("node:fs");
const assert=require("node:assert/strict");
const [base,out]=process.argv.slice(2);
const button=(scope,name)=>scope.getByRole("button",{name,exact:true});

(async()=>{
  fs.mkdirSync(out,{recursive:true});
  const browser=await chromium.launch({channel:"msedge",headless:true,args:["--disable-gpu"]});
  try {
    for(const [width,height] of [[1440,900],[390,844]]) for(const theme of ["dark","light"]){
      const page=await browser.newPage({viewport:{width,height},hasTouch:width<600,colorScheme:theme});
      const errors=[];
      page.setDefaultTimeout(15000);
      page.on("pageerror",e=>errors.push(e.message));
      await page.addInitScript(t=>localStorage.setItem("ff.workbench.theme",t),theme);
      await page.route(/\/api\/quota\//,route=>route.fulfill({json:{supported:false}}));
      await page.goto(base,{waitUntil:"domcontentloaded"});
      await page.locator("#connection[data-state=online]").waitFor();
      if(width<600) await button(page.locator(".mobile-navigation"),"设置").click();
      else await page.locator("#open-settings").click();
      await page.getByRole("button",{name:/变量配置/}).click();
      const vault=page.locator(".secret-settings:visible");
      const row=name=>vault.locator(".secret-row").filter({hasText:name});
      await row("VISIBLE").getByText("edited-value",{exact:true}).waitFor();
      await button(row("VISIBLE"),"编辑").click();
      assert.equal(await vault.locator("textarea").inputValue(),"edited-value");
      await button(vault,"取消").click();
      assert.doesNotMatch(await vault.innerText(),/synthetic-/);
      const screenshot=async(name,scope)=>{
        assert(await scope.evaluate(el=>el.scrollWidth<=el.clientWidth+1),name);
        assert(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth));
        await page.screenshot({path:path.join(out,width+"-"+theme+"-"+name+".png")});
      };
      await screenshot("variables",vault);
      await button(row("HIDDEN"),"临时查看").click();
      const dialog=page.locator(".secret-reveal[open]");
      await dialog.waitFor();
      await screenshot("verify",dialog);
      await dialog.locator("input").fill("24681357");
      await button(dialog,"验证并查看").click();
      await dialog.locator("pre").waitFor();
      assert((await dialog.locator("pre").innerText()).startsWith("synthetic-"));
      if(width===1440 && theme==="dark") {
        const start=Date.now();
        await dialog.waitFor({state:"detached",timeout:34000});
        assert(Date.now()-start>=28000);
      } else if(theme==="light") {
        await page.evaluate(()=>{
          Object.defineProperty(document,"hidden",{configurable:true,value:true});
          document.dispatchEvent(new Event("visibilitychange"));
          delete document.hidden;
          document.dispatchEvent(new Event("visibilitychange"));
        });
      } else await button(dialog,"关闭").click();
      await page.locator(".secret-reveal").waitFor({state:"detached"});
      assert.doesNotMatch(await page.locator("body").innerText(),/synthetic-/);
      if(width<600) await button(page,"← 返回设置").click();
      await page.getByRole("button",{name:/插件管理/}).click();
      const panel=page.locator(".plugin-settings:visible");
      await panel.getByRole("button",{name:/操作授权/}).first().click();
      const editor=panel.locator(".operation-edit");
      await panel.getByLabel("选择配置").selectOption({label:"Beta"});
      const target=editor.getByLabel("授权窗口");
      await target.waitFor();
      assert.match(await target.innerText(),/第二窗口/);
      await editor.getByPlaceholder("查找操作名称或用途").fill("describe");
      await button(editor,"批量授权").click();
      await button(editor,"全选可见项").click();
      assert.equal(await editor.getByLabel("describe_server").isChecked(),true);
      await editor.getByRole("button",{name:/始终允许.*1/}).click();
      await editor.getByRole("button",{name:/保存操作授权/}).click();
      await button(editor,"确认保存").scrollIntoViewIfNeeded();
      await screenshot("operations",editor);
      await Promise.all([page.waitForResponse(r=>r.request().method()==="PUT" && r.url().endsWith("/operations") && r.ok()),
        button(editor,"确认保存").click()]);
      await button(panel,"返回插件管理").click();
      await panel.getByRole("tab",{name:/已授权/}).click();
      await panel.locator(".grant-list .op-line").filter({hasText:"Beta"}).filter({hasText:"第二窗口"}).first().waitFor();
      await panel.getByRole("tab",{name:/已安装/}).click();
      await button(panel,"配置").click();
      const config=page.locator(".plugin-dialog[open]");
      const first=config.locator(".plugin-profile").first();
      await first.locator("summary").click();
      assert.equal(await first.getByLabel("服务器地址").inputValue(),"Alpha.example.test");
      assert.equal(await first.getByLabel("区域").inputValue(),"北区");
      assert(await first.getByLabel("使用 HTTPS").isChecked());
      await first.locator(".plugin-profile-edit").evaluate(el=>el.scrollIntoView({block:"center",behavior:"instant"}));
      await screenshot("profiles",config);
      assert.deepEqual(errors,[]);
      console.log("PASS Edge",width,theme,"variables, one-time unlock, cleared, custom fields, no horizontal overflow");
      await page.close();
    }
  } finally {await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
