const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");

module.exports = async function verifyPhase1Ui(page, api, topic, receiver, sender, create) {
  const directory = process.env.FF_PHASE1_SHOTS;
  if (directory) fs.mkdirSync(directory, {recursive:true});
  const shot = async name => {
    if (directory) await page.screenshot({path:path.join(directory,name+".png"),animations:"disabled"});
  };
  await page.route(/\/api\/quota\/codex(?:\?|$)/,route=>route.fulfill({json:{engine:"codex",supported:true,status:"available",
    buckets:[{name:"5 小时",window:"5 小时",remainingPercent:85},{name:"每周",window:"每周",remainingPercent:92}],
    credits:{balance:"1200"}}}));
  const strip = page.locator("#tiles-strip:visible");
  const state = () => strip.locator(".workstation-chip-group").evaluateAll(chips=>chips.map(chip=>({
    name:chip.querySelector(".workstation-chip-name").textContent.slice(1), offline:chip.dataset.supervision==="offline"
  })));
  const assertGrouped = async () => {
    const rows = await state();
    const model = await api("/state?topic="+topic.id,undefined,"GET");
    const windows = model.windows.filter(row=>row.agent.topicId===topic.id);
    assert.deepEqual(rows.map(row=>row.name),[...windows.filter(row=>row.agent.online),
      ...windows.filter(row=>!row.agent.online)].map(row=>row.agent.name));
    assert.equal(await strip.locator(".workstation-switch-separator").count(),1);
  };
  await api("/windows/"+sender.id+"/stop",{});
  await strip.locator('.workstation-chip-group[data-supervision="offline"]').filter({hasText:sender.name}).waitFor();
  await assertGrouped();
  await api("/windows/"+sender.id+"/start",{});
  await strip.locator('.workstation-chip-group:not([data-supervision="offline"])').filter({hasText:sender.name}).waitFor();
  await api("/windows/"+receiver.id+"/stop",{});
  await strip.locator('.workstation-chip-group[data-supervision="offline"]').filter({hasText:receiver.name}).waitFor();
  await assertGrouped();
  await api("/windows/"+receiver.id+"/start",{});
  const offline = await create("离线候选工位", "third");
  await api("/windows/"+offline.id+"/stop",{});
  await strip.locator('.workstation-chip-group[data-supervision="offline"]').filter({hasText:offline.name}).waitFor();
  await assertGrouped();

  const receiveChip = strip.locator(".workstation-chip").filter({hasText:receiver.name});
  await receiveChip.click();
  const terminal = page.locator('[data-window="'+receiver.id+'"]:visible');
  await page.waitForFunction(id=>window.panes?.get(id)?.view.inputReady,receiver.id);
  const before = (await state()).map(row=>row.name);
  const switches=strip.locator(".workstation-switches");
  await switches.evaluate(el=>{el.parentElement.style.maxWidth="280px";});
  await strip.locator(".workstation-switch-viewport[data-overflow-after]").waitFor();
  await switches.hover();
  await page.mouse.wheel(0,180);
  await strip.locator(".workstation-switch-viewport[data-overflow-before]").waitFor();
  await switches.evaluate(el=>{el.parentElement.style.maxWidth="";el.scrollLeft=0;});
  const expand=strip.getByRole("button",{name:/展开全部/});
  await expand.waitFor();
  await switches.evaluate(el=>{
    const last=el.lastElementChild.getBoundingClientRect();
    const left=el.getBoundingClientRect().left;
    const expand=[...el.children].find(child=>child.textContent.startsWith("展开全部"));
    el.parentElement.style.maxWidth=Math.ceil(last.right-left+2-expand.offsetWidth/2)+"px";
  });
  await strip.locator(".workstation-switch-viewport[data-overflow-after]").waitFor();
  await expand.evaluate(button=>button.click());
  await expand.waitFor({state:"hidden"});
  await strip.locator(".workstation-switch-viewport:not([data-overflow-before]):not([data-overflow-after])").waitFor();
  await switches.evaluate(el=>{el.parentElement.style.maxWidth="";});
  console.log("PASS overflow indicators update when the expand-all control leaves the strip");
  await terminal.locator(".xterm-helper-textarea").focus();
  await page.keyboard.press("Control+b");
  await page.waitForFunction(id=>window.panes?.get(id)?.view.activity==="working",receiver.id);
  assert.deepEqual((await state()).map(row=>row.name),before);
  await page.keyboard.press("Control+u");

  const settings = page.getByRole("dialog",{name:"工作台设置"});
  for (const mode of ["light","dark"]) {
    await page.locator("#open-settings").click();
    await settings.getByLabel("主题模式").selectOption(mode);
    await page.waitForFunction(theme=>document.documentElement.dataset.theme===theme,mode);
    await shot(mode+"-settings");
    await settings.getByRole("button",{name:"MCP 管理",exact:true}).click();
    await page.getByRole("region",{name:"MCP 管理"}).getByRole("button",{name:"ff_collab",exact:true}).waitFor();
    await shot(mode+"-mcp");
    await page.keyboard.press("Escape");
    const newAgent=strip.getByRole("button",{name:"添加 Agent",exact:true});
    if (await newAgent.isVisible()) {
      await newAgent.click();
      await page.locator("#new-dialog[open]").waitFor();
      await shot(mode+"-new-agent");
      await page.keyboard.press("Escape");
    }
    await terminal.locator(".pane-quota").click();
    const selected = strip.locator('[data-current="true"]');
    assert(await selected.isVisible());
    assert.notEqual(await selected.evaluate(el=>getComputedStyle(el).borderTopColor),"rgba(0, 0, 0, 0)");
    const contrast = await page.evaluate(()=>{
      const canvas = document.createElement("canvas");
      canvas.width=canvas.height=1;
      const ctx=canvas.getContext("2d");
      const style=getComputedStyle(document.documentElement);
      function luminance(variable) {
        ctx.fillStyle=style.getPropertyValue(variable).trim();
        ctx.fillRect(0,0,1,1);
        const channels=[...ctx.getImageData(0,0,1,1).data].slice(0,3).map(n=>n/255)
          .map(n=>n<=.04045 ? n/12.92 : ((n+.055)/1.055)**2.4);
        return channels[0]*.2126+channels[1]*.7152+channels[2]*.0722;
      }
      const fg=["--text","--muted","--faint","--accent-text","--done-text","--attention-text","--danger"];
      const bg=["--shell","--stage","--surface","--raised","--terminal"];
      return Math.min(...bg.flatMap(b=>fg.map(f=>{
        const pair=[luminance(b),luminance(f)].sort((a,b)=>a-b);
        return (pair[1]+.05)/(pair[0]+.05);
      })));
    });
    if (mode==="light") assert(contrast>=4.5,contrast);
    console.log(`${mode} minimum across sampled theme text and surfaces: ${contrast.toFixed(2)}:1`);
    await shot(mode+"-tiles");
    const input = page.locator("#group-chat-input");
    if (!await input.isVisible()) await page.locator("#chat-anchor").click();
    await input.fill("@");
    await page.getByRole("listbox",{name:"选择收件人"}).getByRole("option").first().waitFor();
    await shot(mode+"-chat-mentions");
    await input.press("Escape");
    await input.fill("");
    await terminal.locator(".insert-agent").click();
    const choice = page.locator('.mention-choice[aria-selected="true"]').first();
    await choice.waitFor();
    const icon = await choice.evaluate(el=>({mask:getComputedStyle(el,"::before").maskImage,
      color:getComputedStyle(el,"::before").backgroundColor}));
    assert(icon.mask!=="none" && icon.color!=="rgba(0, 0, 0, 0)",icon);
    await shot(mode+"-mentions");
    await page.keyboard.press("Escape");
    await page.getByRole("button",{name:"工位模式",exact:true}).click();
    await page.locator('[data-workstation="'+receiver.id+'"] .desk-bubble-open').click();
    assert(await page.locator("#workstation-strip:visible").isVisible());
    const chips=await page.locator("#workstation-strip .workstation-chip-name").allTextContents();
    assert.deepEqual(chips.map(label=>label.slice(1)),before);
    await shot(mode+"-focus");
    await page.getByRole("button",{name:"多窗口",exact:true}).click();
  }
  console.log("PASS Chromium stable Agent tabs across power and work, both modes, theme surfaces, focus and mention contrast");
};
