const assert = require("node:assert/strict");
const { chromium } = require("playwright");

async function verifyShare(page, url) {
  const directLink = "ffcp://192.0.2.10:5187/share/test";
  const rtcLink = "ffcp://192.0.2.10:5190/signal/test#join.share";
  let rtcBlockReason = "signaling_not_configured";
  let issued = 0;
  await page.addInitScript(() => {
    window.copiedLinks = [];
    Object.defineProperty(navigator, "clipboard", {
      value: { writeText: async text => { window.copiedLinks.push(text); } }
    });
  });
  await page.route("**/api/peers/windows/*", route => route.fulfill({
    json: { enabled: true, permissionMode:"read_only", dedicatedReadOnly:false, direct:true, rtc: rtcBlockReason === null, rtcBlockReason }
  }));
  await page.route("**/api/peers/windows/*/group-share", route => {
    const {connection}=route.request().postDataJSON();
    if (connection==="rtc") issued++;
    return route.fulfill({ json: { link: connection==="rtc"?rtcLink:directLink } });
  });
  await page.goto(url, { waitUntil: "domcontentloaded" });
  const state=await (await page.request.get(url+"/api/state")).json();
  const assigned=state.windows.find(window=>state.federation.sharedWindows.includes(window.agent.id)).agent;
  const topic=page.locator('.topic-tab[data-topic="'+assigned.topicId+'"]');
  if (await topic.getAttribute("aria-current")!=="page") await topic.click();
  const member=page.locator('[data-workstation="'+assigned.id+'"]');
  async function share(){
    await member.hover();
    await member.getByRole("button",{name:"更多工位操作",exact:true}).click();
    await member.getByRole("button",{name:"分享协作",exact:true}).click();
  }
  const dialog = page.locator("#group-collaboration-dialog[open]");
  const connection = dialog.getByLabel("连接方式");
  const rtcDisabled = () => connection.locator('option[value="rtc"]').evaluate(option=>option.disabled);
  const generate = dialog.getByRole("button", { name: "生成协作链接" });
  const copy = dialog.getByRole("button", { name: "复制链接", exact: true });
  const copied = () => page.evaluate(() => window.copiedLinks);
  const close=()=>dialog.getByRole("button",{name:"关闭协作",exact:true}).click();

  await share();
  await dialog.getByText("未配置信令服务器", { exact: true }).waitFor();
  assert.equal(await rtcDisabled(), true);
  assert.equal(await generate.isDisabled(), true);
  assert.deepEqual(await copied(), []);
  assert.equal(issued, 0);
  await dialog.getByLabel("合作用途").fill("直连验证");
  await connection.selectOption("direct");
  await generate.click();
  assert.deepEqual(await copied(), []);
  await copy.click();
  await dialog.getByText("协作链接已复制。",{exact:true}).waitFor();
  assert.equal(new URL((await copied())[0]).pathname,new URL(directLink).pathname);
  await close();
  await dialog.waitFor({ state: "hidden" });

  for (const [reason, message] of [
    ["bridge_missing", "缺少 WebRTC 后台组件"],
    ["signing_key_missing", "生成链接需要签发密钥"],
    ["restart_required", "重启工作台后生效"],
    ["settings_unreadable", "信令设置无法解密，请重新填写"]
  ]) {
    rtcBlockReason = reason;
    await share();
    await dialog.getByText(message, { exact: true }).waitFor();
    assert.equal(await rtcDisabled(), true);
    assert.equal(await dialog.getByText("未配置信令服务器", { exact: true }).count(), 0);
    await close();
    await dialog.waitFor({ state: "hidden" });
  }

  rtcBlockReason = null;
  await share();
  await connection.locator('option[value="rtc"]:not(:disabled)').waitFor({state:"attached"});
  assert.equal(await rtcDisabled(), false);
  assert.equal((await copied()).length,1);
  await dialog.getByLabel("合作用途").fill("信令验证");
  await connection.selectOption("rtc");
  await generate.click();
  await dialog.getByLabel("生成的协作链接",{exact:true}).waitFor();
  assert.equal((await copied()).length,1);
  await copy.click();
  await dialog.getByText("协作链接已复制。",{exact:true}).waitFor();
  assert.equal(issued, 1);
  const generated=new URL((await copied())[1]);
  assert.equal(generated.pathname,new URL(rtcLink).pathname);
  assert.equal(generated.hash,new URL(rtcLink).hash);
  console.log("PASS Chromium share chooser, disabled signaling, and explicit clipboard actions");
}

async function verifySignalingSettings(page, url) {
  await page.goto(url, { waitUntil: "domcontentloaded" });
  await page.locator("#open-settings").click();
  const dialog = page.locator("#settings-dialog[open]");
  await dialog.getByRole("button",{name:"协作连接",exact:true}).click();
  const field = dialog.getByLabel("签发密钥（仅生成链接的一端填写）");
  const fingerprint = dialog.getByLabel("公钥指纹", { exact: true });
  const save = dialog.getByRole("button", { name: "保存信令设置", exact: true });
  const address = dialog.getByLabel("服务地址", { exact: true });
  assert.equal(await address.getAttribute("type"),"password");
  assert.equal(await fingerprint.getAttribute("type"),"password");
  assert.equal(await field.getAttribute("type"),"password");
  await dialog.getByRole("button",{name:"显示信令信息"}).click();
  assert.equal(await address.getAttribute("type"),"text");
  await address.fill(process.env.FF_TEST_SIGNAL_ORIGIN);
  const consoleLine = "FF_SIGNALING_SPKI_SHA256  " + process.env.FF_TEST_SIGNAL_PIN;
  await fingerprint.click();
  await page.keyboard.insertText(consoleLine);
  assert.equal(await fingerprint.inputValue(), consoleLine);
  await field.fill(process.env.FF_TEST_SIGNAL_KEY);
  await dialog.getByText("其他 STUN / TURN 服务器（可选）", { exact: true }).click();
  await dialog.getByRole("button", { name: "添加 STUN / TURN 服务器", exact: true }).click();
  await dialog.getByLabel("STUN / TURN 地址", { exact: true }).fill(process.env.FF_TEST_TURN_URL);
  await dialog.getByLabel("TURN 用户名", { exact: true }).fill("relay-user");
  const relayPassword = dialog.getByLabel("TURN 密码", { exact: true });
  await relayPassword.fill(process.env.FF_TEST_TURN_PASSWORD);
  assert.equal(await relayPassword.getAttribute("type"),"text");
  await dialog.getByRole("button",{name:"隐藏信令信息"}).click();
  for(const secureField of [address,fingerprint,field,relayPassword,dialog.getByLabel("TURN 用户名",{exact:true}),dialog.getByLabel("STUN / TURN 地址",{exact:true})])
    assert.equal(await secureField.getAttribute("type"),"password");
  await dialog.getByRole("button",{name:"显示信令信息"}).click();
  await save.click();
  await dialog.getByText("已保存信令设置", { exact: true }).waitFor();
  assert.equal(await field.inputValue(), "");
  assert.equal(await field.getAttribute("placeholder"), "已保存，留空保留");
  assert.equal(await relayPassword.inputValue(), "");
  assert.equal(await relayPassword.getAttribute("placeholder"), "已保存，留空保留");
  await dialog.getByRole("button", { name: "测试信令连接", exact: true }).click();
  await dialog.getByText("信令连接成功，公钥指纹已核对", { exact: true }).waitFor();
  await dialog.getByRole("button", { name: "关闭配置", exact: true }).click();
  await dialog.waitFor({ state: "hidden" });
  const reload = page.waitForResponse(response =>
    new URL(response.url()).pathname === "/api/peers/signaling/settings" && response.request().method() === "GET" && response.ok());
  await page.locator("#open-settings").click();
  await reload;
  await dialog.getByRole("button",{name:"协作连接",exact:true}).click();
  assert.equal(await address.getAttribute("type"),"password");
  assert.equal(await fingerprint.getAttribute("type"),"password");
  assert.equal(await relayPassword.getAttribute("type"),"password");
  await dialog.getByRole("button", { name: "测试信令连接", exact: true }).waitFor();
  await page.waitForFunction(pin => document.querySelector('input[placeholder="可粘贴服务器控制台的整行指纹"]')?.value === pin,
    process.env.FF_TEST_SIGNAL_PIN.toUpperCase());
  assert.equal(await dialog.getByLabel("服务地址", { exact: true }).inputValue(), process.env.FF_TEST_SIGNAL_ORIGIN);
  assert.equal(await field.inputValue(), "");
  assert.equal(await field.getAttribute("placeholder"), "已保存，留空保留");
  assert.equal(await dialog.getByLabel("STUN / TURN 地址", { exact: true }).inputValue(), process.env.FF_TEST_TURN_URL);
  assert.equal(await relayPassword.inputValue(), "");
  assert.equal(await relayPassword.getAttribute("placeholder"), "已保存，留空保留");
  console.log("PASS Chromium saves TURN settings, verifies TLS and restores settings without credentials on reopen");
}

async function verify(url, mode) {
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH || undefined });
  try {
    const page = await browser.newPage();
    if (mode === "share") return await verifyShare(page, url);
    if (mode === "signaling-settings") return await verifySignalingSettings(page, url);
    await page.goto(url, { waitUntil: "domcontentloaded" });
    const dialog = page.locator("#federation-dialog[open]");
    const title = dialog.getByRole("heading", { name: mode === "application" ? "外部协作申请" : "发送附件授权" });
    await title.waitFor({ timeout: 15_000 });
    if (mode === "application") {
      assert(await dialog.getByText("后台传输验证", { exact: true }).isVisible());
      assert(await dialog.getByRole("button", { name: "同意", exact: true }).isEnabled());
      assert(await dialog.getByRole("button", { name: "拒绝", exact: true }).isEnabled());
    } else {
      assert(await dialog.getByText("intro.txt", { exact: true }).isVisible());
      assert(await dialog.getByRole("button", { name: "永久授权此 Agent", exact: true }).isEnabled());
      await dialog.getByRole("button", { name: "单次授权", exact: true }).click();
      await dialog.waitFor({ state: "hidden", timeout: 10_000 });
    }
    console.log(`PASS Chromium ${mode} approval dialog`);
  } finally {
    await browser.close();
  }
}

verify(...process.argv.slice(2)).catch(error => { console.error(error); process.exitCode = 1; });
