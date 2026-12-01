const assert = require("node:assert/strict");
const path = require("node:path");
const {chromium} = require("playwright");
const [base, project] = process.argv.slice(2);

async function verify() {
  const browser = await chromium.launch({executablePath:process.env.CHROME_PATH});
  try {
    const page = await browser.newPage({viewport:{width:1360,height:840}});
    page.setDefaultTimeout(8000);
    const errors = [], reads = [], sent = [];
    page.on("pageerror", error=>errors.push(error.message));
    page.on("request", req=>{
      const match = new URL(req.url()).pathname.match(/^\/api\/topics\/([^/]+)\/chat$/);
      if (match) (req.method()==="POST"?sent:reads).push(match[1]);
    });
    const secondProject = path.join(path.dirname(project),"two");
    async function setProject(folder) {
      const result=await page.request.put(base+"/api/project",{data:{path:folder}});
      assert(result.ok(),await result.text());
    }
    async function group(name, folder) {
      const result=await page.request.post(base+"/api/topics",{data:{name,project:folder}});
      assert(result.ok(),await result.text());
      return result.json();
    }
    const start=await group("起始组",project), oldA=await group("旧偏好 A",project);
    await setProject(secondProject);
    const slow=await group("慢请求组",secondProject), latest=await group("目标组",secondProject), oldB=await group("旧偏好 B",secondProject);
    await setProject(project);
    await page.addInitScript(()=>{
      window.chatReadGates=new Map();
      const fetchNormally=window.fetch.bind(window);
      window.fetch=(url,options)=>{
        const matching=window.chatReadGates.get(url);
        const response=fetchNormally(url,options);
        if (!matching || options?.method!=="GET") return response;
        matching.started=true;
        return Promise.all([response,matching.ready]).then(([result])=>result);
      };
    });

    const row=item=>page.locator('.topic-choice[data-topic="'+item.id+'"] .topic-label');
    const mask=page.locator("#navigation-loading");
    const stage=page.locator("#workspace-stage");
    const input=page.getByRole("textbox",{name:"群聊消息"});
    const anchor=page.locator(".chat-compose-topic");
    const send=page.locator(".chat-send");
    const title=page.locator(".current-topic-title");
    const key=folder=>folder.startsWith("/")?folder:folder.toLowerCase().replaceAll("/","\\");
    async function poisonPreferences() {
      await page.evaluate(entries=>entries.forEach(([key,id])=>localStorage.setItem("lx.agent.workbench.selectedTopic."+key,id)),
        [[key(project),oldA.id],[key(secondProject),oldB.id]]);
    }
    async function waitForGroup(item) {
      await page.waitForFunction(id=>document.querySelector('.topic-choice[data-topic="'+id+'"]')?.dataset.selected==="true",item.id);
      await page.waitForFunction(()=>!document.getElementById("workspace-stage").inert);
      assert.equal(await title.innerText(),item.name);
      assert.match(await anchor.innerText(),new RegExp(item.name));
      assert(await mask.isHidden());
    }
    function hold(routePath,method="GET") {
      let release, seen;
      const observed=new Promise(resolve=>{seen=resolve;});
      const gate=new Promise(resolve=>{release=resolve;});
      return page.route("**"+routePath,async route=>{
        if (route.request().method()!==method) return route.fallback();
        seen();
        await gate;
        await route.continue().catch(()=>{}); // A superseded group can abort its first chat read.
      },{times:1}).then(()=>({observed,release}));
    }
    const chatPath=item=>"/api/topics/"+item.id+"/chat";
    async function holdChat(item) {
      const route=chatPath(item);
      await page.evaluate(route=>{
        const gate={started:false};
        gate.ready=new Promise(resolve=>{gate.release=resolve;});
        window.chatReadGates.set(route,gate);
      },route);
      return {
        observed:page.waitForFunction(route=>window.chatReadGates.get(route)?.started,route),
        release:()=>page.evaluate(route=>{
          window.chatReadGates.get(route)?.release();
          window.chatReadGates.delete(route);
        },route)
      };
    }

    await page.goto(base);
    await row(start).press("Enter");
    await waitForGroup(start);
    reads.length=0;
    const otherProject=page.locator("#project-tabs > ul > li").filter({has:page.locator('.project-select[aria-label^="'+secondProject.replaceAll("\\","\\\\")+' ·"]')});
    const openProject=otherProject.locator(".project-select");
    if (await openProject.getAttribute("aria-expanded")==="false") await openProject.click();
    await input.fill("只保留在起始组的草稿");
    await poisonPreferences();
    const switchingProject=await hold("/api/project","PUT");
    const blocked=await holdChat(slow);
    await row(slow).click();
    await switchingProject.observed;
    await mask.waitFor();
    assert.equal(await mask.innerText(),"正在切换到「慢请求组」");
    assert.equal(await input.inputValue(),"只保留在起始组的草稿");
    assert(await input.isDisabled());
    assert(await send.isDisabled());
    await page.locator("#group-chat-input").evaluate(el=>el.dispatchEvent(new KeyboardEvent("keydown",{key:"Enter",bubbles:true,cancelable:true})));
    await page.locator(".chat-composer").evaluate(form=>form.dispatchEvent(new Event("submit",{bubbles:true,cancelable:true})));
    assert.deepEqual(sent,[]);
    assert.equal(await mask.locator("img").getAttribute("src"),await page.locator(".platform-mark img").getAttribute("src"));
    assert((await mask.boundingBox()).height<40,"the slow switch uses a compact indicator");
    if (process.env.FF_TOPIC_SWITCH_SCREENSHOT) await page.screenshot({path:process.env.FF_TOPIC_SWITCH_SCREENSHOT});
    await page.emulateMedia({reducedMotion:"reduce"});
    assert.equal(await mask.locator("img").evaluate(el=>getComputedStyle(el).animationName),"none");
    switchingProject.release();
    await blocked.observed;
    assert(await stage.evaluate(el=>el.inert));

    const redirected=await holdChat(latest);
    await row(latest).press("Enter");
    await redirected.observed;
    await mask.filter({hasText:"正在切换到「目标组」"}).waitFor();
    await blocked.release();
    assert.equal(await mask.innerText(),"正在切换到「目标组」");
    assert(await stage.evaluate(el=>el.inert),"the superseded read must not unlock the current group");
    await redirected.release();
    await waitForGroup(latest);

    for (let index=0;index<12;index++) {
      await poisonPreferences();
      const item=index%2===0?start:latest;
      const begin=Date.now();
      await row(item).press("Enter");
      await waitForGroup(item);
      assert(Date.now()-begin<950,"fast switch must not wait a full second");
      assert(await row(item).evaluate(el=>document.activeElement===el),"group navigation must not focus the terminal");
    }
    assert(!reads.some(id=>id===oldA.id || id===oldB.id),"cross-project selection rendered a stale preferred group");
    assert.deepEqual(sent,[]);

    const projectWrite=await hold("/api/project","PUT");
    await row(start).press("Enter");
    await projectWrite.observed;
    await row(latest).press("Enter");
    projectWrite.release();
    await waitForGroup(latest);
    assert(!reads.includes(oldA.id));

    await row(start).press("Enter");
    await waitForGroup(start);
    assert.equal(await input.inputValue(),"只保留在起始组的草稿");
    await row(start).press("Enter");
    assert(await mask.isHidden());
    await page.route("**"+chatPath(latest),route=>route.fulfill({status:503,json:{error:"群聊暂时不可用"}}),{times:1});
    await row(latest).press("Enter");
    await waitForGroup(latest);
    assert(await title.isVisible());
    await page.getByText("群聊暂时不可用",{exact:false}).first().waitFor();
    await input.fill("确认发往目标组");
    await input.press("Enter");
    await page.locator(".chat-message .chat-text").getByText("确认发往目标组",{exact:true}).waitFor();
    assert.deepEqual(sent,[latest.id]);
    assert.deepEqual(errors,[]);
    console.log("PASS 12 cross-project switches, newer selection, 150ms loading, send guard, draft, focus and failure recovery");
  } finally {
    await browser.close();
  }
}

verify().catch(error=>{console.error(error);process.exitCode=1;});
