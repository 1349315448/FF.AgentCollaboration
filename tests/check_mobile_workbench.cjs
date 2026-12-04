const assert = require("node:assert/strict");
const { readFileSync } = require("node:fs");
const path = require("node:path");
const { chromium } = require("playwright");

const {base, topic, window:windowId, decision, screenshots} = JSON.parse(readFileSync(0,"utf8"));
const message = "这条消息来自工作台用户。复制操作应和发送者及时间排在同一行。";
const longPath = "D:\\Tools\\" + "very-long-program-installation-directory-".repeat(5) + "\\bin\\engine.exe";
const remoteDevices = [
  {id:"phone",name:"正在使用的跨端手机 · 工作台测试",kind:"phone",online:true,transport:"webrtc"},
  {id:"desktop",name:"研发部门备用电脑与长设备名称".repeat(3),kind:"desktop",online:false,lastActive:"2026-12-04T08:10:00Z"},
];
const master = `<!doctype html><meta name="viewport" content="width=device-width,initial-scale=1">
  <style>html,body,iframe{width:100%;height:100%;border:0;margin:0;display:block}</style>
  <iframe name="workbench" src="/portal/app"></iframe>
  <script>
  addEventListener("message",event=>{
    if(event.origin!==location.origin||event.data.type!=="portal-socket")return;
    const port=event.ports[0];
    port.postMessage({type:"open"});
    port.postMessage({type:"socket-data",binary:false,data:JSON.stringify({cols:80,rows:24,replayThrough:1})});
    const text=new TextEncoder().encode("Win-x64 / Codex platform terminal\\r\\n\\r\\nWorkspace ready.\\r\\n\\r\\n> ");
    const data=new Uint8Array(text.length+8);
    new DataView(data.buffer).setBigInt64(0,1n,true);
    data.set(text,8);
    port.postMessage({type:"socket-data",binary:true,data});
  });
  </script>`;

async function installFixtures(page, remote) {
  let locked = remote;
  await page.addInitScript(entry=>{
    window.EventSource = new Proxy(window.EventSource,{construct(target,args) {
      if (!String(args[0]).endsWith("/platform-transcript/stream")) return Reflect.construct(target,args);
      const stream = { onmessage:null, close:()=>clearTimeout(timer) };
      const timer = setTimeout(()=>stream.onmessage?.({data:JSON.stringify({
        revision:1,firstId:1,reset:true,entries:[entry],
      })}),0);
      return stream;
    }});
  },{id:1,kind:"turn",turn:1,inProgress:false,input:{text:"检查手机端终端的两行头部。",author:"我"},
    answer:"终端视图与富文本对话共用当前 Agent 和输入框。"});
  const stateUrl = url=>url.pathname==="/api/state";
  await page.route(stateUrl, async route=>{
    const response = await route.fetch();
    if (!response.ok()) return route.fulfill({response});
    const state = await response.json();
    state.version="1.0.23";
    const member = state.windows.find(view=>view.agent.id===windowId);
    if (member) {
      Object.assign(member,{terminal:"mobile-viewport-fixture",activity:"idle",inputReady:true,
        effectiveTerminalMode:"platform",nativeInbox:true,platformStatus:{toolCount:0,used:2400,size:20000}});
      member.agent.online=true;
    }
    return route.fulfill({response,json:state});
  });
  await page.route("**/api/access/privacy",route=>route.fulfill({json:{configured:true,remote,locked,others:remote?2:0}}));
  await page.route("**/api/access/privacy/remote-unlock",route=>{
    locked=false;
    return route.fulfill({status:204});
  });
  await page.route("**/api/access/devices",route=>route.fulfill({json:{devices:remoteDevices}}));
  await page.route("**/api/email",route=>route.fulfill({json:{
    presets:[{id:"qq",label:"QQ 邮箱",host:"smtp.qq.com",port:465,security:"ssl"}],
    settings:{provider:"qq",enabled:true,address:"mobile-fixture@example.test",host:"smtp.qq.com",port:465,security:"ssl"},
    hasPassword:true,
  }}));
  await page.route(url=>url.pathname==="/api/engines",route=>route.fulfill({json:{codex:true,qwen:true,antigravity:false}}));
  await page.route(url=>/^\/api\/engines\/[^/]+\/release$/.test(url.pathname),route=>{
    const installed = !route.request().url().includes("/antigravity/");
    return route.fulfill({json:{installed:{installed,version:"1.23.456-preview",path:longPath},
      latestVersion:"1.24.0",status:"available",canUpdate:true}});
  });
  await page.route("**/api/environment",route=>route.fulfill({json:[
    {id:"node",name:"Node.js",ready:true,description:longPath},
    {id:"winget",name:"WinGet",ready:false,description:"安装应用程序安装程序后即可继续。",repair:"store"},
  ]}));
  if (remote) {
    await page.route("**/mobile-portal-fixture",route=>route.fulfill({contentType:"text/html; charset=utf-8",body:master}));
    await page.route("**/portal/app",async route=>{
      const response = await route.fetch({url:base+"/"});
      const headers = response.headers();
      headers["content-security-policy"] = headers["content-security-policy"].replace("frame-ancestors 'none'","frame-ancestors 'self'");
      return route.fulfill({response,headers});
    });
  }
}

async function noDuplicateIds(root) {
  const duplicates = await root.evaluate(()=>{
    const ids = [...document.querySelectorAll("[id]")].map(node=>node.id);
    return [...new Set(ids.filter((name,index)=>ids.indexOf(name)!==index))];
  });
  assert.deepEqual(duplicates,[]);
}

async function noOverflow(root, selector) {
  const overflow = await root.evaluate((_,selector)=>{
    const visible = node => node.getClientRects().length>0 && getComputedStyle(node).visibility!=="hidden";
    const candidates = [...document.querySelectorAll(selector)].filter(visible);
    if (!candidates.length) return ["No visible match for "+selector];
    return candidates.flatMap(node=>{
      const box=node.getBoundingClientRect();
      const style=getComputedStyle(node);
      const clipped = style.textOverflow==="ellipsis" || ["auto","scroll"].includes(style.overflowX);
      const rects=[...node.querySelectorAll("button,input,select,label,p,h1,h2,h3,strong,small")]
        .filter(visible).flatMap(child=>{
          const rect=child.getBoundingClientRect();
          return rect.left>=box.left-.75 && rect.right<=box.right+.75 ? [] : [child.id||child.className||child.textContent.slice(0,35)];
        });
      return box.left>=-.75 && box.right<=document.documentElement.clientWidth+.75 &&
        (clipped || node.scrollWidth<=node.clientWidth) && !rects.length ? [] :
        [{selector,id:node.id,className:node.className,width:node.clientWidth,scroll:node.scrollWidth,rects}];
    });
  },selector);
  assert.deepEqual(overflow,[]);
}

async function noOverlap(root, label, selectors) {
  const results = await root.evaluate((_, selectors)=>{
    const boxes=selectors.flatMap(selector=>[...document.querySelectorAll(selector)].filter(node=>node.getClientRects().length)
      .map(node=>({selector,box:node.getBoundingClientRect().toJSON()})));
    return boxes.flatMap((a,index)=>boxes.slice(index+1).filter(b=>
      Math.min(a.box.right,b.box.right)-Math.max(a.box.left,b.box.left)>1 &&
      Math.min(a.box.bottom,b.box.bottom)-Math.max(a.box.top,b.box.top)>1
    ).map(b=>[a.selector,b.selector]));
  },selectors);
  assert.deepEqual(results,[],label+" overlap");
}

async function phone(browser, width, height) {
  const context=await browser.newContext({viewport:{width,height},hasTouch:true,serviceWorkers:"block",reducedMotion:"reduce"});
  const page=await context.newPage();
  const errors=[];
  page.on("pageerror",error=>errors.push(error.message));
  const save=name=>page.screenshot({path:path.join(screenshots,`${width}x${height}-${name}.png`)});
  try {
    await installFixtures(page,true);
    await page.goto(base+"/mobile-portal-fixture");
    const app=page.frameLocator("iframe");
    const shell=app.locator("#topic-shell");
    const nav=app.getByRole("navigation",{name:"手机工作区"});
    const tab=name=>nav.getByRole("button",{name,exact:true});
    const showSettings=()=>tab("设置").click();
    const settings=app.locator(".mobile-settings");
    const back=()=>settings.getByRole("button",{name:"← 返回设置"}).click();
    const row=name=>settings.getByRole("button",{name:new RegExp("^"+name)});
    await app.getByText(message,{exact:true}).waitFor();
    await app.locator(".remote-access-banner").getByText("主电脑已隐私锁屏").waitFor();
    await noDuplicateIds(shell);
    assert.equal(await app.locator(".topbar").evaluate(node=>node.getBoundingClientRect().height),44);
    assert.equal(await app.locator(".project-switcher-name").evaluate(node=>
      node.scrollWidth>node.clientWidth && getComputedStyle(node).textOverflow==="ellipsis"),true);
    assert.deepEqual(await app.locator(".topbar-right button:visible").evaluateAll(nodes=>nodes.map(node=>node.id)),["toggle-inspector"]);
    await noOverflow(shell,".topbar,.remote-access-banner,.mobile-navigation");
    await noOverlap(shell,"topbar",[".project-switcher-button","#toggle-inspector",".remote-access-banner"]);
    await noOverlap(shell,"copy",[".chat-message[data-mine=true]:last-child header strong",
      ".chat-message[data-mine=true]:last-child header time",".chat-message[data-mine=true]:last-child header button"]);
    const copyOrder=await app.getByText(message,{exact:true}).evaluate(text=>{
      const header=text.closest("article").querySelector("header");
      return header.querySelector("button[aria-label='复制消息']").getBoundingClientRect().left>=header.querySelector("time").getBoundingClientRect().right;
    });
    assert(copyOrder);
    await save("群聊与锁屏横幅");

    await app.getByRole("button",{name:"另有 2 台设备"}).click();
    await settings.locator(".settings-page-header h1").getByText("远程与设备").waitFor();
    await app.locator(".remote-device-row").first().waitFor();
    assert.equal(await tab("设置").getAttribute("aria-pressed"),"true");
    assert.equal(await app.locator("#settings-dialog[open]").count(),0);
    assert.equal(await settings.evaluate(node=>node.clientWidth),width);
    await noOverflow(shell,".mobile-settings,.settings-scroll,.remote-device-row");
    await noOverlap(shell,"device card",[".remote-device-row:first-of-type strong",".remote-device-row:first-of-type .remote-device-title small",
      ".remote-device-row:first-of-type .remote-device-controls button"]);
    await save("设置-远程与设备");
    await back();
    await row("远程与设备").getByText("1 台在线").waitFor();
    await row("邮件提醒").getByText("已开启").waitFor();
    await noOverflow(shell,".settings-index,.settings-index-group ul,.settings-index-group button");
    await noDuplicateIds(shell);
    await save("设置-分类");
    await row("CLI 引擎").click();
    await app.getByText("1.23.456-preview",{exact:false}).first().waitFor();
    assert.equal(await app.locator(".health-title .health-ok").first().evaluate(node=>getComputedStyle(node).whiteSpace),"nowrap");
    await noOverflow(shell,".mobile-settings,.settings-scroll,.health-row");
    await noOverlap(shell,"engine cards",[".health-title strong",".health-title span",".engine-actions button"]);
    await save("设置-CLI");
    await settings.locator("#settings-environment .health-row").last().scrollIntoViewIfNeeded();
    await noOverflow(shell,"#settings-environment .health-row");
    await save("设置-运行环境");
    await back();
    await row("邮件提醒").click();
    await settings.getByLabel("邮箱地址").waitFor();
    await noOverflow(shell,".settings-email,.settings-email .dialog-actions");
    await save("设置-邮件提醒");
    await back();
    await row("常规与外观").click();
    await settings.locator("#path-data_dir").waitFor();
    await noOverflow(shell,".mobile-settings,.settings-scroll,.path-setting");
    await save("设置-常规");
    await back();
    for (const title of ["MCP 管理","Skills 管理","协作连接","快捷键"]) {
      await row(title).click();
      await settings.locator(".settings-page-header h1").getByText(title,{exact:true}).waitFor();
      await noOverflow(shell,".mobile-settings,.settings-scroll");
      await noDuplicateIds(shell);
      await back();
    }

    await tab("小组").click();
    const groups=app.locator(".mobile-topics");
    await groups.getByText("小组",{exact:true}).waitFor();
    assert.equal(await groups.getByText("已归档",{exact:true}).count(),1);
    const group=groups.locator(".mobile-topic-card[aria-current=page]");
    await group.getByText("1/2",{exact:true}).waitFor();
    const otherGroup=groups.getByRole("button",{name:/视觉验收与发布准备/});
    assert.equal(await otherGroup.locator(".tag-inbox").textContent(),"1");
    await noOverflow(shell,".mobile-topic-list,.mobile-topic-card");
    await noOverlap(shell,"topic",[".mobile-topic-title strong",".mobile-topic-title small"]);
    await save("小组");
    await groups.getByRole("button",{name:"＋ 新建"}).click();
    await app.getByRole("dialog",{name:"创建小组"}).getByRole("button",{name:"取消"}).click();
    await otherGroup.click();
    await app.locator("#navigation-loading").waitFor({state:"hidden"});
    assert.equal(await tab("群聊").getAttribute("aria-pressed"),"true");
    await tab("小组").click();
    assert.equal(await otherGroup.getAttribute("aria-current"),"page");
    await groups.getByRole("button",{name:/手机端 UI 验收/}).click();
    await app.getByText(message,{exact:true}).waitFor();

    await tab("成员与终端").click();
    await app.locator(`[data-workstation="${windowId}"] .desk-bubble-open`).click();
    const header=app.locator("#primary-panes .pane-header");
    await header.getByRole("button",{name:"对话",exact:true}).waitFor();
    assert.equal(await app.locator("#workstation-strip kbd").isVisible(),false);
    const chips=app.locator("#workstation-strip .workstation-chip");
    assert.match(await chips.first().getAttribute("aria-label"),/^@离线组长 · 组长/);
    assert.equal(await chips.first().getByRole("img",{name:"本话题组长"}).count(),1);
    assert.equal(await chips.first().locator(".agent-light").count(),1);
    assert.match(await chips.nth(1).getAttribute("aria-label"),/^@负责平台适配的全栈开发 Agent/);
    await chips.first().scrollIntoViewIfNeeded();
    await save("组长标签");
    await noOverflow(shell,"#primary-panes .pane-header");
    await noOverlap(shell,"pane header",["#primary-panes .terminal-power","#primary-panes .platform-view-switch",
      "#primary-panes .status-label","#primary-panes .pane-header-more","#primary-panes .tile-engine","#primary-panes .pane-quota"]);
    const layout=await header.evaluate(node=>[
      node.querySelector(".platform-view-switch").getBoundingClientRect().bottom,
      node.querySelector(".tile-engine").getBoundingClientRect().top,
    ]);
    assert(layout[1]>=layout[0],"Model and view tabs should occupy different rows");
    await app.locator(".platform-rich-view").getByText("终端视图与富文本对话共用当前 Agent 和输入框。").waitFor();
    await save("成员与终端-对话");
    await header.getByRole("button",{name:"终端",exact:true}).click();
    await app.locator("#primary-panes .xterm").waitFor();
    await save("成员与终端-终端");
    await app.getByRole("button",{name:"解除主电脑锁屏"}).click();
    assert.equal(await app.getByText("主电脑已隐私锁屏",{exact:true}).count(),0);
    await showSettings();
    assert.equal(await nav.getByRole("button").count(),4);
    await noDuplicateIds(shell);
    assert.deepEqual(errors,[]);
    console.log(`PASS ${width}x${height} mobile navigation, settings, pane and overflow checks`);
  } catch (error) {
    const frame = page.frames().find(frame=>frame.name()==="workbench");
    if (frame) console.error("Active surface:",(await frame.locator("body").innerText({timeout:1000}).catch(()=>"-")).slice(0,400));
    if (errors.length) console.error("Page errors:",errors);
    throw error;
  } finally { await context.close(); }
}

async function desktop(browser) {
  const context=await browser.newContext({viewport:{width:1280,height:800},serviceWorkers:"block",reducedMotion:"reduce"});
  const page=await context.newPage();
  try {
    await installFixtures(page,false);
    await page.goto(base);
    const shell=page.locator("#topic-shell");
    await page.getByText(message,{exact:true}).waitFor();
    const card=page.getByRole("region",{name:"确认试用范围"});
    await card.getByText("stage-two",{exact:true}).waitFor();
    await page.screenshot({path:path.join(screenshots,"1280x800-通用授权卡.png")});
    const decisionResult=page.waitForResponse(response=>response.url().endsWith("/confirmations/"+decision+"/decide")&&response.request().method()==="POST");
    await card.getByRole("button",{name:"本机试用",exact:true}).click();
    assert.equal((await (await decisionResult).json()).result.choiceId,"local");
    await card.getByText("用户已选择：本机试用",{exact:true}).waitFor();
    const toggle=page.locator("#toggle-inspector");
    const inspector=page.locator("#inspector-shell");
    const showAttachment=()=>page.evaluate(()=>window.dispatchEvent(new CustomEvent("ff:open-chat-files",{
      detail:{selected:"preview",files:[{name:"示例.md",key:"preview",route:"/fixture-preview"}]}
    })));
    await page.route("**/api/fixture-preview?view=text",route=>route.fulfill({
      json:{kind:"text",path:"示例.md",content:"隔离附件"}
    }));
    assert.equal(await toggle.getAttribute("aria-pressed"),"false");
    await showAttachment();
    const previewHeading=inspector.locator(".inspector-preview-heading");
    const back=previewHeading.getByRole("button",{name:"返回",exact:true});
    await back.waitFor();
    assert.equal(await toggle.getAttribute("aria-pressed"),"true");
    assert.equal(await previewHeading.evaluate(node=>node.firstElementChild?.textContent),"返回");
    assert.equal(await inspector.getByRole("button",{name:/关闭/}).count(),1);
    await inspector.getByText("隔离附件",{exact:true}).waitFor();
    await page.screenshot({path:path.join(screenshots,"1280x800-附件预览.png")});
    await back.click();
    await inspector.getByRole("tab",{name:"文件",exact:true}).waitFor();
    await showAttachment();
    await back.waitFor();
    await inspector.getByRole("button",{name:"关闭右侧抽屉"}).click();
    await inspector.waitFor({state:"hidden"});
    assert.equal(await toggle.getAttribute("aria-pressed"),"false");
    await toggle.click();
    await inspector.getByRole("tab",{name:"文件",exact:true}).waitFor();
    assert.equal(await back.count(),0);
    await toggle.click();
    await page.locator("#open-settings").click();
    const dialog=page.locator("#settings-dialog");
    assert.equal(await dialog.evaluate(node=>node.matches(":modal")),true);
    await dialog.locator("#settings-category-connection").click();
    await dialog.getByLabel("本端名称").and(dialog.locator("input:enabled")).waitFor();
    await dialog.locator("#settings-category-engines").click();
    await dialog.getByText("1.23.456-preview",{exact:false}).first().waitFor();
    assert.equal(await page.locator(".mobile-navigation").isVisible(),false);
    await noDuplicateIds(shell);
    await page.screenshot({path:path.join(screenshots,"1280x800-桌面设置.png")});
    const original = await dialog.locator("#settings-paths").elementHandle();
    await dialog.getByRole("button",{name:"关闭配置"}).click();
    await page.setViewportSize({width:375,height:667});
    await page.getByRole("navigation",{name:"手机工作区"}).getByRole("button",{name:"设置",exact:true}).click();
    await page.locator(".settings-index").getByRole("button",{name:/常规与外观/}).click();
    assert.equal(await original.evaluate(node=>node===document.querySelector(".mobile-settings #settings-paths")),true);
    await noDuplicateIds(shell);
    console.log("PASS desktop inspector back, a single close, reopening without preview, toggle state and settings DOM on resize");
  } finally { await context.close(); }
}

(async()=>{
  const browser=await chromium.launch({headless:true,executablePath:process.env.CHROME_PATH,args:["--disable-gpu","--disable-software-rasterizer"]});
  try {
    for (const [width,height] of [[390,844],[375,667]]) await phone(browser,width,height);
    await desktop(browser);
  } finally { await browser.close(); }
})().catch(error=>{console.error(error);process.exitCode=1;});
