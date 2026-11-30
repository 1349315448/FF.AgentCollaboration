const assert = require("node:assert/strict");
const { chromium } = require("playwright");
const [base, project] = process.argv.slice(2);

async function verify() {
  const browser = await chromium.launch({executablePath:process.env.CHROME_PATH});
  try {
    const page = await browser.newPage({viewport:{width:1360,height:840}});
    page.setDefaultTimeout(8000);
    const errors = [];
    page.on("pageerror", error => errors.push(error.message));
    const groups = [];
    for (const name of ["起始组", "开发组", "设计组"]) {
      const response = await page.request.post(base + "/api/topics", {data:{name, project}});
      assert(response.ok(), await response.text());
      groups.push(await response.json());
    }
    const [start, slow, latest] = groups;
    const row = group => page.locator('.topic-choice[data-topic="' + group.id + '"] .topic-label');
    const mask = page.locator("#navigation-loading");
    const stage = page.locator("#workspace-stage");
    const title = page.locator(".current-topic-title");
    const waitForGroup = async group => {
      await page.waitForFunction(name => document.querySelector(".current-topic-title")?.textContent === name, group.name);
      await mask.waitFor({state:"hidden"});
      assert.equal(await stage.evaluate(el => el.inert || el.hasAttribute("aria-busy")), false);
    };
    // Keep the first group chat request in flight while its workspace snapshot renders.
    const gates = new Map();
    function holdChat(group) {
      let release;
      gates.set("/api/topics/" + group.id + "/chat", new Promise(resolve => { release = resolve; }));
      return release;
    }
    await page.route("**/api/topics/*/chat", async route => {
      const path = new URL(route.request().url()).pathname;
      const gate = gates.get(path);
      if (gate) {
        gates.delete(path);
        await gate;
      }
      await route.continue();
    });
    await page.goto(base);
    await row(start).press("Enter");
    await waitForGroup(start);
    const releaseSlow = holdChat(slow);
    await row(slow).click();
    await mask.waitFor();
    assert.equal(await mask.innerText(), "正在切换到「开发组」");
    assert.equal(await stage.evaluate(el => el.inert), true);
    await page.waitForFunction(() => document.querySelector(".navigation-mark img")?.naturalWidth > 0);
    assert.equal(await mask.locator("img").evaluate(el => getComputedStyle(el).animationName), "nav-logo-flip");
    const bounds = await mask.boundingBox(), workspace = await page.locator("main.workspace").boundingBox();
    assert.deepEqual(bounds, workspace);
    if (process.env.FF_TOPIC_SWITCH_SCREENSHOT) await page.screenshot({path:process.env.FF_TOPIC_SWITCH_SCREENSHOT});
    await page.waitForTimeout(450);
    assert(await mask.isVisible());

    await page.emulateMedia({reducedMotion:"reduce"});
    const releaseLatest = holdChat(latest);
    await row(latest).press("Enter");
    assert.equal(await mask.innerText(), "正在切换到「设计组」");
    assert.equal(await mask.locator("img").evaluate(el => getComputedStyle(el).animationName), "none");
    releaseSlow();
    await page.waitForTimeout(450);
    assert(await mask.isVisible(), JSON.stringify(await page.evaluate(() => ({
      title:document.querySelector(".current-topic-title")?.textContent,
      notice:document.querySelector(".chat-notice")?.textContent,
      error:document.querySelector("#connection-error")?.textContent
    }))) + " " + errors.join(", "));
    releaseLatest();
    await waitForGroup(latest);

    await row(latest).press("Enter");
    assert(await mask.isHidden());
    await page.route("**/api/topics/" + start.id + "/chat", route =>
      route.fulfill({status:503,contentType:"application/json",body:JSON.stringify({error:"群聊暂时不可用"})}), {times:1});
    await row(start).press("Enter");
    await waitForGroup(start);
    assert.equal(await title.innerText(), start.name);
    assert(await page.getByText("群聊暂时不可用", {exact:false}).first().isVisible());
    assert.deepEqual(errors, []);
    console.log("PASS topic switch mask, original mark, slow chat, rapid reselection, reduced motion, same group and failed chat");
  } finally {
    await browser.close();
  }
}

verify().catch(error => { console.error(error); process.exitCode = 1; });
