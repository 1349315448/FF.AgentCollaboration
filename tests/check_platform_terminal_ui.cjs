const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const { execFileSync } = require("node:child_process");
const { chromium } = require("playwright");

const [base, antigravity, codex, directory, db] = process.argv.slice(2);
const apiPath = (window, action) => "/api/windows/" + window + "/" + action;

async function verify() {
  fs.mkdirSync(directory, {recursive:true});
  const browser = await chromium.launch({ executablePath:process.env.CHROME_PATH || undefined });
  const page = await browser.newPage({ viewport:{width:1440,height:900} });
  page.setDefaultTimeout(12000);
  const api = async (url, data, method="PUT") => {
    const response = await page.request.fetch(base+url,{method,data});
    assert(response.ok(), await response.text());
    return response.status() === 204 ? null : response.json();
  };
  const focused = id => page.locator('[data-window="'+id+'"]:visible');
  async function openApproval(pane) {
    const action=pane.locator(".pane-approval");
    if (!await action.isVisible()) await pane.locator(".pane-more").click();
    await action.click();
  }
  const waitView = (id, mode) => page.waitForFunction(({id,mode})=>{
    const pane=window.panes?.get(id);
    return pane?.agent.online && pane.view.effectiveTerminalMode===mode;
  },{id,mode});
  async function save(dialog, button, route, shot, fail=false, reduced=false, confirm=false) {
    const original = await button.textContent();
    await button.waitFor();
    let proceed, start, calls=0;
    const ready = new Promise(resolve=>{ start=resolve; });
    const held = new Promise(resolve=>{ proceed=resolve; });
    const url = base+route;
    const handler = async intercepted => {
      if (intercepted.request().method()!=="PUT") { await intercepted.continue(); return; }
      calls++;
      start();
      await held;
      if (fail) await intercepted.fulfill({status:409,json:{error:"隔离测试 · 保存冲突"}});
      else await intercepted.continue();
    };
    await page.route(url,handler);
    try {
      await button.click();
      if (confirm) await page.locator("#confirm-action").getByRole("button",{name:"关闭",exact:true}).click();
      await button.locator('xpath=self::*[@aria-busy="true"]').waitFor();
      assert(await button.isDisabled());
      assert.match(await button.textContent(),/^正在/);
      const spinner = await button.evaluate(el=>{
        const style=getComputedStyle(el,"::before");
        return [style.content,style.animationName,style.borderInlineEndColor];
      });
      assert.equal(spinner[0],'""');
      assert.equal(spinner[1],reduced?"none":"save-spin");
      assert.equal(spinner[2],"rgba(0, 0, 0, 0)");
      await Promise.race([ready,page.waitForTimeout(5000).then(()=>{assert(calls,"请求未发出");})]);
      await page.keyboard.press("Escape");
      assert(await dialog.isVisible());
      await button.evaluate(element=>element.click());
      assert.equal(calls,1);
      if (shot) await page.screenshot({path:path.join(directory,shot+".png")});
      const finished=page.waitForResponse(response=>response.url()===url && response.request().method()==="PUT");
      proceed();
      const response=await finished;
      assert.equal(response.ok(),!fail,await response.text());
      if (fail) {
        await dialog.getByRole("alert").filter({hasText:"隔离测试 · 保存冲突"}).waitFor();
        assert.equal(await button.getAttribute("aria-busy"),null);
        assert.equal(await button.textContent(),original);
        assert(await button.isEnabled());
      } else await dialog.waitFor({state:"hidden"});
    } finally {
      proceed();
      await page.unrouteAll({behavior:"wait"});
    }
  }
  try {
    await page.goto(base);
    await page.getByRole("button",{name:"工位模式",exact:true}).click();
    const modelBubble=page.locator('[data-workstation="'+antigravity+'"] .desk-model');
    await modelBubble.waitFor({state:"attached"});
    assert.equal(await modelBubble.textContent(),"Large");
    assert.match(await modelBubble.getAttribute("title"),/当前会话模型/);
    await page.getByRole("button",{name:"多窗口",exact:true}).click();
    await waitView(antigravity,"platform");
    const header=focused(antigravity).locator(".tile-engine");
    assert.match(await header.getAttribute("title"),/当前会话模型/);
    assert(!/启动设置/.test(await header.textContent()));
    const config=page.locator("#pane-session-dialog");
    const approval=page.locator("#approval-dialog");
    const federation=page.locator("#federation-dialog");
    for (const theme of ["light","dark"]) {
      await page.locator("#open-settings").click();
      const settings=page.getByRole("dialog",{name:"工作台设置"});
      await settings.getByLabel("主题模式").selectOption(theme);
      await page.waitForFunction(value=>document.documentElement.dataset.theme===value,theme);
      await page.keyboard.press("Escape");
      const pane=focused(antigravity);
      const composer=pane.locator(".pane-composer textarea"), status=pane.locator(".platform-status-bar");
      if (theme==="light") {
        await composer.fill("receipt-hold-failure");
        await composer.press("Enter");
        await status.getByText("等待模型响应…",{exact:true}).waitFor();
        await page.waitForFunction(id=>window.panes?.get(id)?.view.inbox.some(item=>
          item.text==="receipt-hold-failure" && item.state==="writing" && item.nativeOffer==="claimed"),antigravity);
        const queue=pane.locator(".pane-send-queue");
        assert.equal(await queue.getByText("receipt-hold-failure",{exact:true}).count(),0);
        await composer.fill("receipt-still-queued");
        await composer.press("Enter");
        const queued=queue.locator("li").filter({hasText:"receipt-still-queued"});
        await queued.getByText(/待发送|待领取/).waitFor();
        await queue.locator("li").filter({hasText:"receipt-hold-failure"}).getByText("待核对",{exact:true}).waitFor();
        await status.locator('xpath=self::*[@data-phase="idle"]').waitFor();
      }
      await composer.fill("trace-display-fixture");
      await composer.press("Enter");
      await status.locator('xpath=self::*[@data-phase="thinking"]').waitFor();
      assert.match(await status.locator(".platform-status-action").getAttribute("title"),/思考中 · 核对终端/);
      assert.match(await status.locator(".platform-status-meta").getAttribute("title"),/164.8k\/475k · 34.7%/);
      assert(await status.evaluate(el=>el.nextElementSibling.matches(".pane-composer")));
      await page.screenshot({path:path.join(directory,theme+"-platform-thinking.png")});
      await status.locator('xpath=self::*[@data-phase="tool"]').waitFor();
      assert.match(await status.locator(".platform-status-action").getAttribute("title"),/工具调用中 \(\d+\)/);
      await page.screenshot({path:path.join(directory,theme+"-platform-tool.png")});
      await status.locator('xpath=self::*[@data-phase="idle"]').waitFor();
      await pane.locator(".pane-header-more").click();
      await pane.locator(".pane-settings").click();
      await config.locator("#config-terminal-mode").locator('option[value="native"]').waitFor({state:"attached"});
      await config.locator("#config-model:not(:disabled)").waitFor();
      await config.locator("#config-terminal-mode").selectOption("native");
      assert.equal(await config.locator("#config-model").inputValue(),"fixture-large");
      const configButton=config.locator("#config-save");
      const configRoute=apiPath(antigravity,"config");
      await save(config,configButton,configRoute,theme+"-agent-restart",true);
      await save(config,configButton,configRoute);
      await waitView(antigravity,"native");

      await openApproval(pane);
      await approval.locator("#approval-choice").selectOption("auto");
      const approvalButton=approval.locator("#apply-approval"), approvalRoute=apiPath(antigravity,"approval");
      await save(approval,approvalButton,approvalRoute,theme+"-approval-restart",true);
      await save(approval,approvalButton,approvalRoute);
      await openApproval(pane);
      await approval.locator("#approval-choice").selectOption("ask");
      await page.emulateMedia({reducedMotion:"reduce"});
      await save(approval,approval.locator("#save-approval"),approvalRoute,theme+"-approval-save",true,true);
      await save(approval,approval.locator("#save-approval"),approvalRoute,null,false,true);
      await page.emulateMedia({reducedMotion:"no-preference"});

      await api(configRoute,{name:"ACP fixture",terminalMode:"platform"});
      await waitView(antigravity,"platform");
      await api(apiPath(codex,"stop"),{},"POST");
      // Seed existing sharing in the isolated database, then exercise the real
      // disable and restart route without a Windows TLS key.
      execFileSync("python",["-c",[
        "import sqlite3,sys,uuid",
        "with sqlite3.connect(sys.argv[1]) as db:",
        "    db.execute(\"INSERT INTO fed_share VALUES(?,?,'read_only')\",(sys.argv[2],uuid.uuid4().hex))",
        "    db.execute(\"INSERT OR REPLACE INTO settings VALUES(?,'1')\",('peer_reader.'+sys.argv[2],))"
      ].join("\n"),db,codex]);
      await api(apiPath(codex,"start"),{},"POST");
      await page.waitForFunction(id=>window.panes?.get(id)?.agent.online && window.panes.get(id).agent.dedicatedReadOnly,codex);
      const peer=focused(codex);
      await peer.locator(".pane-header-more").click();
      await peer.locator(".fed-badge").click();
      const enable=federation.getByLabel("开启外部协作");
      await enable.uncheck();
      const peerButton=federation.locator(".save-progress");
      assert.equal(await peerButton.textContent(),"保存并重启 Agent");
      const peerRoute="/api/peers/windows/"+codex;
      await save(federation,peerButton,peerRoute,theme+"-federation-restart",true,false,true);
      await save(federation,peerButton,peerRoute,null,false,false,true);
      const share=await api(peerRoute,undefined,"GET");
      assert.equal(share.dedicatedReadOnly,false);
      assert.equal(share.enabled,false);
    }
    console.log("PASS Chromium light/dark: saved model source, 4 loading actions, reduced motion, single request, failure restore and successful save");
  } finally { await browser.close(); }
}
verify().catch(error=>{ console.error(error); process.exitCode=1; });
