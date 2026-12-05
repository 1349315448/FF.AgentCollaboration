const assert = require("node:assert/strict");
const fs = require("node:fs");
const { chromium } = require("playwright");

async function verify() {
  const [base, id, capture] = process.argv.slice(2);
  const entries = JSON.parse(fs.readFileSync(capture, "utf8"));
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try {
    for (const viewport of [{ width: 1280, height: 800 }, { width: 390, height: 844 }]) {
      const page = await browser.newPage({ viewport });
      page.setDefaultTimeout(12000);
      await page.route(url => url.pathname === "/api/state", async route => {
        const response = await route.fetch();
        const state = await response.json();
        const window = state.windows.find(view => view.agent.id === id);
        Object.assign(window, { activity: "idle", inputReady: true, effectiveTerminalMode: "platform", terminal: "controlled-browser-test" });
        window.agent.online = true;
        await route.fulfill({ response, json: state });
      });
      await page.route("**/api/windows/" + id + "/platform-transcript/stream", route =>
        route.fulfill({contentType: "text/event-stream", body: "data: " +
          JSON.stringify({ revision: 1, firstId: entries[0].id, entries, reset: true }) + "\n\n"}));
      await page.goto(base, { waitUntil: "domcontentloaded" });
      if (viewport.width < 600) {
        await page.getByRole("navigation", {name: "手机工作区"}).getByRole("button", {name: "成员与终端", exact: true}).click();
        await page.locator('[data-mobile-agent="' + id + '"] .mobile-agent-open').click();
      } else {
        await page.getByRole("button", { name: "多窗口", exact: true }).click();
      }
      const pane = page.locator('[data-window="' + id + '"]:visible');
      const turn = pane.locator(".platform-turn").filter({hasText: "failure-after-ack"});
      const error = turn.locator(".platform-turn-error").filter({hasText: "本轮未完成"});
      await error.waitFor();
      assert.match(await error.textContent(), /429.*Provider cannot complete/s);
      assert.match(await error.textContent(), /\nAvailable again at 23:47 UTC\+8\. Choose another model\./);
      assert.equal(await error.locator("div").evaluate(element => getComputedStyle(element).whiteSpace), "pre-wrap");
      assert.equal(await turn.locator(".platform-answer").textContent(), "PARTIAL_OUTPUT");
      assert.doesNotMatch(await turn.textContent(), /fake-wire-secret|FOREIGN_TURN_ERROR/);
      const recovered = pane.locator(".platform-turn").filter({hasText: "retry-fixture"});
      assert.equal(await recovered.getByText("引擎重试提示", {exact: true}).count(), 1);
      assert.equal(await recovered.getByText("本轮未完成", {exact: true}).count(), 0);
      console.log("PASS browser " + viewport.width + "px: readable original error, retained response and retry history");
      await page.close();
    }
  } finally {
    await browser.close();
  }
}

verify().catch(error => { console.error(error); process.exitCode = 1; });
