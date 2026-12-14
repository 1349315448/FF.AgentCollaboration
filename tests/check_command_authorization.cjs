const assert=require("node:assert/strict");
const fs=require("node:fs");
const path=require("node:path");
const {chromium}=require("playwright");
const [base,topic,leader,link,otherLink,fixture,output]=process.argv.slice(2);
const views=JSON.parse(fs.readFileSync(fixture,"utf8"));

(async ()=>{
  const browser=await chromium.launch({executablePath:process.env.CHROME_PATH,headless:true,args:["--disable-gpu"]});
  try {
    for (const [width,height] of [[1280,800],[390,844]]) {
      const mobile=width<600;
      const page=await browser.newPage({viewport:{width,height},hasTouch:mobile});
      page.setDefaultTimeout(10000);
      const pageErrors=[];
      page.on("pageerror",error=>pageErrors.push(error.message));
      let shown="working";
      let remoteState="working";
      await page.route(/\/api\/quota\//,route=>route.fulfill({json:{supported:false}}));
      await page.route(/\/api\/state(?:\?|$)/,async route=>{
        const response=await route.fetch();
        if (!response.ok()) return route.fulfill({response});
        const data=await response.json();
        data.windows=data.windows.map(row=>row.agent.id===leader?{...row,...views[shown]}:row);
        const remote=views.remote[remoteState];
        const group=data.federation.groups.find(row=>row.id===link);
        if (group) {
          group.connected=true;
          group.recipients=group.recipients.map(row=>row.key===remote.key?remote:row);
        }
        return route.fulfill({response,json:data});
      });
      await page.goto(base);
      await page.locator("#connection[data-state=online]").waitFor();
      const bar=page.getByRole("navigation",{name:"手机工作区"});
      const chat=page.getByRole("region",{name:"小组群聊"});
      async function selectGroup() {
        if(mobile){
          await bar.getByRole("button",{name:"小组",exact:true}).click();
          await page.locator(".mobile-topic-list button.mobile-topic-card").filter({has:page.getByText("开发组",{exact:true})}).click();
        } else {
          if ((await page.locator("#project-switcher-trigger").getAttribute("title")).includes("project-a")===false) {
            await page.locator("#project-switcher-trigger").click();
            await page.locator('.project-popover-choice[title$="project-a"]').click();
          }
          await page.locator('.topic-tab[data-topic="'+topic+'"]').click();
        }
      }
      await selectGroup();
      const quick=chat.locator(".chat-application-actions").getByRole("checkbox",{name:"指挥授权",exact:true});
      await quick.waitFor();
      assert.equal(await quick.isChecked(),false);
      const dialog=page.locator("#group-collaboration-dialog[open]");
      await chat.locator(".chat-header-actions").getByRole("button",{name:/^协作/}).click();
      await dialog.getByRole("button",{name:/^协作管理/}).click();
      await dialog.getByRole("button",{name:/^我开放的/}).click();
      await dialog.getByRole("button",{name:/^移动端/}).click();
      const setting=dialog.getByRole("checkbox",{name:"指挥授权",exact:true});
      assert.equal(await setting.count(),0);
      await dialog.locator(".group-members-panel select").selectOption("all");
      assert.equal(await setting.isChecked(),false);
      const getLinks=async()=> (await (await page.request.get(base+"/api/peers")).json()).groups;
      async function toggle(on) {
        await setting.setChecked(on);
        const saved=page.waitForResponse(r=>r.url().endsWith("/peers/groups/"+link)&&r.request().method()==="PUT");
        await dialog.getByRole("button",{name:/^保存/}).click();
        assert.equal((await saved).status(),204);
        await dialog.getByText("已保存",{exact:true}).waitFor();
        const links=await getLinks();
        assert.equal(links.find(row=>row.id===link).policy.commandAuthorized,on);
        assert.equal(links.find(row=>row.id===otherLink).policy.commandAuthorized,true);
        assert.equal(links.find(row=>row.id===link).configuredMembers.length,1);
      }
      await toggle(true);
      await dialog.locator(".group-collab-summary .group-command-badge").waitFor();
      assert(await dialog.evaluate(el=>el.scrollWidth<=el.clientWidth+1 &&
        el.getBoundingClientRect().right<=innerWidth+1));
      await page.screenshot({path:path.join(output,width+"-指挥授权.png")});
      await toggle(false);
      await dialog.locator(".group-collab-summary .group-command-badge").waitFor({state:"detached"});
      await dialog.getByRole("button",{name:"关闭协作"}).click();

      const mobileState=page.locator('[data-mobile-agent="'+leader+'"] .mobile-agent-state');
      if(mobile){
        await bar.getByRole("button",{name:"成员与终端",exact:true}).click();
        await mobileState.filter({hasText:"后台执行中"}).waitFor();
        await page.locator('[data-mobile-agent="'+views.remote.working.key+'"][data-supervision="working"]').waitFor();
      } else {
        await page.getByRole("group",{name:"工作区布局"}).getByRole("button",{name:"工位模式",exact:true}).click();
        const card=page.locator('[data-workstation="'+leader+'"]');
        await card.locator(".desk-bubble-open[aria-label*='后台执行中']").waitFor();
        const effect=await card.locator(".monitor-led-halo").evaluate(el=>getComputedStyle(el).animationName);
        assert.equal(effect,"monitor-working-breathe");
        const remote=page.locator('[data-workstation="'+views.remote.working.key+'"]');
        await remote.and(page.locator('[data-supervision="working"]')).waitFor();
        await remote.locator('.cubicle-scene[data-pose="typing"] .cubicle-code-sweep').waitFor();
      }
      assert(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth+1));
      await page.screenshot({path:path.join(output,width+"-工位后台执行.png")});
      shown="idle";
      remoteState="idle";
      await page.reload();
      await page.locator("#connection[data-state=online]").waitFor();
      await selectGroup();
      if (mobile) await bar.getByRole("button",{name:"成员与终端",exact:true}).click();
      const done=mobile?mobileState.filter({hasText:"空闲"}):
        page.locator('[data-workstation="'+leader+'"] .desk-bubble-open[aria-label*="空闲"]');
      await done.waitFor();
      if (mobile) {
        await page.locator('[data-mobile-agent="'+views.remote.idle.key+'"][data-supervision="idle"]').waitFor();
      } else {
        const remote=page.locator('[data-workstation="'+views.remote.idle.key+'"]');
        await remote.and(page.locator('[data-supervision="idle"]')).waitFor();
        await remote.locator('.cubicle-scene[data-pose="phone"] .cubicle-phone-glow').waitFor();
      }
      assert.deepEqual(pageErrors,[]);
      console.log("PASS",width,height,"approval default, enable/disable, badge, background work, completion, no overflow");
      await page.close();
    }
  }finally{await browser.close();}
})().catch(error=>{console.error(error);process.exitCode=1;});
