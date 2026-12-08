const assert = require("node:assert/strict");
const path = require("node:path");
const { chromium } = require("playwright");

(async () => {
  const [base, out, w, h] = process.argv.slice(2);
  const width = Number(w), height = Number(h), mobile = width < 600;
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try {
    const page = await browser.newPage({ viewport: { width, height }, isMobile: mobile });
    const errors = [];
    page.on("pageerror", error => errors.push(error.message));
    await page.goto(base);
    if (mobile) {
      await page.getByRole("navigation", { name: "手机工作区" }).getByRole("button", { name: "设置", exact: true }).click();
      await page.locator(".settings-index").getByRole("button", { name: /常规与外观/ }).click();
    } else {
      const modes = page.getByRole("group", { name: "工作区布局" });
      await modes.getByRole("button", { name: "聊天模式" }).click();
      await page.locator("#group-workspace[data-mode=chat]").waitFor();
      assert.ok(await page.locator("#group-chat").isVisible());
      assert.ok(await page.locator("#workspace-layout").isHidden());
      await modes.getByRole("button", { name: "工位模式" }).click();
      await page.locator("#group-workspace[data-mode=workstation]").waitFor();
      await modes.getByRole("button", { name: "聊天模式" }).click();
      await page.reload();
      await page.locator("#group-workspace[data-mode=chat]").waitFor();
      await page.locator("#open-settings").click();
    }
    const cache = page.locator("section").filter({ has: page.getByRole("heading", { name: "工作台缓存清理" }) }).last();
    const history = page.locator("section").filter({ has: page.getByRole("heading", { name: "群聊与协作消息清理" }) }).last();
    const clean = cache.getByRole("button", { name: "清理无引用缓存" });
    await cache.getByText("可清理 1 个文件、0 个目录（4 B）", { exact: true }).waitFor();
    await clean.click();
    await cache.getByRole("status").filter({ hasText: /已清理 1 个文件.*4 B/ }).waitFor();
    await cache.getByText("可清理 0 个文件、0 个目录（0 B）", { exact: true }).waitFor();
    assert.equal(await clean.isEnabled(), false);
    assert.equal(await history.getByRole("button").count(), 4);
    await history.getByText("仅清理群聊历史与 Agent 收发流水，保留 Agent 会话记忆、知识库和归档文档。").waitFor();
    const confirm = page.locator("#confirm-action");
    await history.getByRole("button", { name: "全部清理" }).click();
    await confirm.getByRole("button", { name: "取消" }).click();
    await history.getByRole("button", { name: "全部清理" }).click();
    await confirm.getByRole("button", { name: "全部清理" }).click();
    await history.getByRole("status").filter({ hasText: /已清理 .* 条消息记录/ }).waitFor();
    await cache.getByText(/可清理 [1-9]\d* 个文件/).waitFor();
    assert.ok(await clean.isEnabled());
    const scroll = page.locator(".settings-scroll:visible");
    assert.ok(await scroll.evaluate(node => node.scrollWidth <= node.clientWidth + 1));
    await history.scrollIntoViewIfNeeded();
    await page.screenshot({ path: path.join(out, `${width}x${height}-storage-cleanup.png`) });
    await clean.click();
    await cache.getByText("可清理 0 个文件、0 个目录（0 B）", { exact: true }).waitFor();
    assert.deepEqual(errors, []);
    console.log(`PASS ${width}×${height}, cleanup actions, confirmation, refreshed totals and layout`);
  } finally {
    await browser.close();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
