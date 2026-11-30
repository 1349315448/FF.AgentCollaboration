const assert = require("node:assert/strict");
const {chromium} = require("playwright");

(async () => {
  const [base, topic, source, session, project] = process.argv.slice(2);
  const browser = await chromium.launch({headless:true,executablePath:process.env.CHROME_PATH});
  try {
    const page = await browser.newPage();
    await page.goto(base);
    if (source==="finish") {
      const section=page.locator("li[data-project]").filter({has:page.locator('.project-button[title^="'+project.replaceAll("\\","\\\\")+'"]')}).first();
      const toggle=section.locator(".project-select").first();
      if (await toggle.getAttribute("aria-expanded")==="false") await toggle.click();
      const row=page.locator('.topic-choice[data-topic="'+topic+'"]');
      await row.hover();
      await row.getByRole("button",{name:"归档",exact:true}).click();
      await page.locator("#mention-notice").filter({hasText:"Agent 已释放"}).waitFor();
      console.log("PASS archive action reports release in the workbench");
      return;
    }
    await page.locator('.topic-choice[data-topic="'+topic+'"] .topic-label').click();
    const branch=page.locator('li[data-nav-topic="'+topic+'"]');
    const arrow=branch.locator(".topic-choice .tree-arrow").first();
    if (await arrow.getAttribute("aria-expanded")==="false") await arrow.click();
    await branch.getByRole("button",{name:"＋Agent",exact:true}).click();
    const picker = page.locator("#released-window");
    await picker.selectOption(source);
    await page.waitForFunction(id => document.getElementById("history-session").value===id, session,{timeout:20000});
    assert.equal(await page.locator("#agent-project-path").textContent(),project);
    assert.equal(await page.locator('#agent-engine input:checked').inputValue(),"codex");
    assert.equal(await page.locator("#new-dialog").getAttribute("data-topic"),topic);
    assert.equal(await page.locator("#session-source").inputValue(),"history");
    assert(await page.locator("#create-agent").isEnabled());
  } finally {
    await browser.close();
  }
  console.log("PASS browser old-session picker preserves destination topic, original project, engine and selected history");
})().catch(error=>{console.error(error);process.exitCode=1;});
