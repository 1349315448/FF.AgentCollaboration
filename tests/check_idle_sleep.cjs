const assert = require("node:assert/strict");
const path = require("node:path");
const { chromium } = require("playwright");

(async () => {
  const [base, out] = process.argv.slice(2);
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try {
    for (const [width, height] of [[1280, 800], [390, 844], [375, 667]]) {
      const page = await browser.newPage({ viewport: { width, height }, isMobile: width < 600 });
      const errors = [];
      page.on("pageerror", error => errors.push(error.message));
      try {
        const reads=[];
        page.on("request",req=>{
          const path=new URL(req.url()).pathname;
          if (req.method()==="GET" && /^\/api\/settings\/(idle-sleep|failed-turn-retry|cache|logs)$/.test(path)) reads.push(path);
        });
        await page.goto(base);
        if (width >= 600) {
          await page.locator("#open-settings").click();
          await page.locator("#settings-category-general").click();
        } else {
          await page.getByRole("navigation", { name: "手机工作区" }).getByRole("button", { name: "设置", exact: true }).click();
          await page.locator(".settings-index").getByRole("button", { name: /常规与外观/ }).click();
        }
        const input = page.getByLabel("空闲自动休眠（分钟）");
        const save = page.getByRole("button", { name: "保存休眠设置" });
        const feedback = page.locator("#idle-sleep-feedback");
        await input.waitFor();
        await page.locator("#idle-sleep-minutes:enabled").waitFor();
        assert.equal(await input.inputValue(), width >= 600 ? "0" : "20");
        if(width>=768) {
          await input.fill("35");
          await page.locator("#settings-category-shortcuts").click();
          await page.locator("#settings-category-general").click();
          assert.equal(await input.inputValue(),"35");
          assert.equal(reads.filter(path=>path.endsWith("/idle-sleep")).length,1);
          assert.equal(await page.locator("#settings-dialog").evaluate(el=>el.getBoundingClientRect().right),width);
          await page.locator("#settings-wide").click();
          assert.equal(await page.locator("#settings-dialog").evaluate(el=>el.offsetWidth),900);
          await page.locator("#settings-wide").click();
        }
        await input.fill("4");
        await save.click();
        assert.equal(await input.getAttribute("aria-invalid"), "true");
        assert.equal(await feedback.textContent(), "请输入 0 或 5–1440 之间的整数");
        await input.fill(width >= 600 ? "20" : "5");
        await save.click();
        await feedback.filter({ hasText: "休眠设置已保存" }).waitFor();
        const ids = await page.locator("[id]").evaluateAll(nodes => nodes.map(node => node.id));
        assert.equal(ids.filter(id => id === "idle-sleep-minutes").length, 1);
        const scroll = page.locator(".settings-scroll:visible");
        assert.ok(await scroll.evaluate(node => node.scrollWidth <= node.clientWidth + 1));
        await input.scrollIntoViewIfNeeded();
        await page.screenshot({ path: path.join(out, `${width}x${height}-idle-sleep.png`) });
        if (width < 600) {
          await input.fill("20");
          await save.click();
          await page.locator("#idle-sleep-minutes:enabled").waitFor();
          assert.equal(await input.inputValue(), "20");
        }
        assert.deepEqual(errors, []);
        console.log(`PASS ${width}×${height}, validation, save and settings layout`);
      } finally {
        await page.close();
      }
    }
  } finally {
    await browser.close();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
