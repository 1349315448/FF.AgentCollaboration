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
const portalSource=readFileSync(path.join(__dirname,"../src/FF.AgentCollaboration.Signaling/PortalAssets/client.js"),"utf8");
const tunnelSource=portalSource.slice(portalSource.indexOf("class Tunnel {"),portalSource.indexOf("  onPacket("))+"}";
const frameSource=portalSource.slice(portalSource.indexOf("function showWorkbench("),portalSource.indexOf("async function open("));
const master = `<!doctype html><meta name="viewport" content="width=device-width,initial-scale=1">
  <style>html,body,iframe{width:100%;height:100%;border:0;margin:0;display:block}</style>
  <style>[hidden]{display:none!important}</style>
  <form id="reconnect" hidden><button type="button">重连</button><output></output></form>
  <script>
  const gate=document.getElementById("reconnect"),form=gate,result=gate.querySelector("output"),tab="fixture";
  let iframe,active,frameCredential,opening=false;
  ${tunnelSource}
  ${frameSource}
  showWorkbench("fixture");
  iframe.name="workbench";
  window.dropPortalFixture=()=>{
    const socket={};
    active=new Tunnel(socket,new Uint8Array(32),"test");
    socket.onclose();
  };
  form.querySelector("button").onclick=()=>showWorkbench("fixture");
  addEventListener("message",event=>{
    if(event.origin!==location.origin||event.source!==document.querySelector("iframe").contentWindow)return;
    const port=event.ports[0];
    if(event.data.type==="portal-attachment"){
      const {path,headers}=event.data;
      const parts=[];
      port.onmessage=async({data})=>{
        if(data.type==="upload"){parts.push(data.data);port.postMessage({type:"upload-ack"});}
        if(data.type!=="upload-end")return;
        try {
          const reply=await fetch(path,{method:"POST",headers,body:new Blob(parts)});
          port.postMessage({type:"response",status:reply.status});
          port.postMessage({type:"data",data:new Uint8Array(await reply.arrayBuffer())});
          port.postMessage({type:"end"});
        } catch {port.postMessage({type:"error"});}
        finally {port.close();}
      };
      return;
    }
    if(event.data.type!=="portal-socket")return;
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
    await page.route(url=>url.pathname==="/portal/app",async route=>{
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
    async function reconnectWithDraft(composer,text) {
      const field=composer.getByRole("textbox");
      const picture=composer.getByText(/群聊图片\.png|手机测试\.png/);
      await picture.waitFor();
      const frame=await page.locator("iframe").elementHandle();
      await page.evaluate(()=>window.dropPortalFixture());
      await page.getByRole("button",{name:"重连",exact:true}).waitFor();
      await page.locator("iframe").waitFor({state:"hidden"});
      await page.getByRole("button",{name:"重连",exact:true}).click();
      assert.ok(await frame.evaluate(node=>node===document.querySelector("iframe")));
      assert.equal(await field.inputValue(),text);
      await picture.waitFor();
    }
    const nav=app.getByRole("navigation",{name:"手机工作区"});
    async function checkKeyboard(field,source) {
      await field.focus();
      await nav.waitFor();
      const draft=await field.inputValue();
      if (source==="visual") {
        await page.evaluate(()=>{
          const viewport=window.visualViewport;
          Object.defineProperty(viewport,"height",{value:innerHeight-260,configurable:true});
          viewport.dispatchEvent(new Event("resize"));
        });
      } else {
        await page.setViewportSize({width,height:height-240});
      }
      await nav.waitFor({state:"hidden"});
      assert.equal(await field.evaluate(node=>document.activeElement===node),true);
      await save(source==="visual"?"群聊-键盘隐藏底栏":"窗格-键盘隐藏底栏");
      if (source==="visual") {
        await page.evaluate(()=>{
          delete window.visualViewport.height;
          window.visualViewport.dispatchEvent(new Event("resize"));
        });
      } else {
        await page.setViewportSize({width,height});
      }
      await nav.waitFor();
      assert.equal(await field.evaluate(node=>document.activeElement===node),true);
      assert.equal(await field.inputValue(),draft);
      assert.equal(await nav.getByRole("button").count(),4);
    }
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

    const composer=app.locator("#group-chat .chat-composer");
    const field=composer.locator("#group-chat-input");
    await checkKeyboard(field,"visual");
    await composer.getByRole("button",{name:"选择收件人",exact:true}).click();
    const picker=app.getByRole("dialog",{name:"选择收件人"});
    await picker.waitFor();
    assert.equal(await picker.evaluate(node=>node.matches(":modal") && document.activeElement.id!=="group-chat-input"),true);
    await save("群聊-收件人列表");
    await picker.getByRole("option",{name:/负责平台适配/}).click();
    assert.equal(await field.evaluate(node=>node===document.activeElement),true);
    assert.match(await field.inputValue(),/^@负责平台适配/);
    const chosen=await field.inputValue();
    await field.evaluate((node,prefix)=>{
      const set=Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype,"value").set;
      node.dispatchEvent(new CompositionEvent("compositionstart",{bubbles:true}));
      for (const text of ["n","ni","你","你好","你","你好"]) {
        set.call(node,prefix+text);
        node.setSelectionRange(node.value.length,node.value.length);
        node.dispatchEvent(new InputEvent("input",{bubbles:true,inputType:"insertCompositionText",data:text,isComposing:true}));
      }
      node.dispatchEvent(new CompositionEvent("compositionend",{bubbles:true,data:"你好"}));
    },chosen);
    assert.equal(await field.inputValue(),chosen+"你好");
    await composer.locator('.chat-editor[data-highlight="true"]').waitFor();
    await save("群聊-中文输入保留收件人");
    await field.evaluate(node=>{
      Object.defineProperty(window,"visualViewport",{configurable:true,value:Object.assign(new EventTarget(),{
        width:innerWidth,height:430,offsetTop:0,offsetLeft:0
      })});
      node.setSelectionRange(node.value.length,node.value.length);
    });
    await field.press("End");
    await field.press("Space");
    await field.press("#");
    const inline=app.locator('.chat-member-picker[data-presentation="keyboard"]');
    await inline.waitFor();
    assert.ok(await inline.evaluate(node=>node.getBoundingClientRect().bottom<=window.visualViewport.height));
    await inline.getByRole("button",{name:"收起键盘"}).click();
    const refs=app.getByRole("dialog",{name:"引用成员"});
    await refs.waitFor();
    await refs.getByRole("button",{name:"关闭成员选择"}).click();
    await field.fill("");
    await field.evaluate(()=>delete window.visualViewport);
    // Simulate a WebKit-controlled frame that cannot pass a file attachment through fetch.
    await shell.evaluate(()=>{
      const send=window.fetch;
      window.fetch=(input,init)=>{
        if (init?.method==="POST" && init.body &&
          (String(input).endsWith("/chat") || String(input).endsWith("/messages"))) {
          throw new Error("attachment POST escaped the portal bridge");
        }
        return send(input,init);
      };
    });
    const image=Buffer.from("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+j2m0AAAAASUVORK5CYII=","base64");
    const pdf=Buffer.alloc(75_000,129);
    await composer.locator('input[type="file"]').setInputFiles([
      {name:"群聊图片.png",mimeType:"image/png",buffer:image},
      {name:"群聊文件.pdf",mimeType:"application/pdf",buffer:pdf},
    ]);
    const outgoing=`群聊断线草稿 ${width}×${height}`;
    await field.fill(outgoing);
    await reconnectWithDraft(composer,outgoing);
    const groupRoute=url=>url.pathname===`/api/topics/${topic}/chat`;
    let previousId;
    const loseReceipt=async route=>{
      if (route.request().method()!=="POST") return route.fallback();
      const reply=await route.fetch();
      assert.equal(reply.status(),200);
      previousId=(await reply.json()).id;
      await route.abort("connectionreset");
    };
    await page.route(groupRoute,loseReceipt);
    await composer.getByRole("button",{name:"发送",exact:true}).click();
    await composer.getByRole("alert").filter({hasText:/远程上传中断/}).waitFor();
    await reconnectWithDraft(composer,outgoing);
    await page.unroute(groupRoute,loseReceipt);
    const groupSent=page.waitForResponse(response=>new URL(response.url()).pathname===`/api/topics/${topic}/chat`&&response.request().method()==="POST");
    await composer.getByRole("button",{name:"发送",exact:true}).click();
    const groupResponse=await groupSent;
    assert.equal(groupResponse.status(),200);
    const {id:post}=await groupResponse.json();
    assert.equal(post,previousId);
    const history=await (await page.request.get(`${base}/api/topics/${topic}/chat`)).json();
    const attachments=history.find(row=>row.id===post).attachments;
    assert.equal(history.filter(row=>row.text===outgoing).length,1);
    assert.deepEqual(attachments.map(item=>item.name),["群聊图片.png","群聊文件.pdf"]);
    for(const [index,bytes] of [image,pdf].entries()) {
      const saved=await page.request.get(`${base}/api/topics/${topic}/chat/${post}/attachments/${attachments[index].key}`);
      assert.equal(saved.status(),200);
      assert.deepEqual(await saved.body(),bytes);
    }
    await save("群聊-文件与图片提交");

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
    const groups=app.locator(".mobile-topics:not(.mobile-agents)");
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
    const mobileList=app.locator(".mobile-agents");
    await mobileList.getByRole("heading",{name:/成员/}).waitFor();
    assert.equal(await app.locator(".office-room").count(),0);
    assert.match(await mobileList.locator(".mobile-agent-open").first().textContent(),/离线组长/);
    assert.equal(await mobileList.locator(".mobile-agent-card").first().getByRole("img",{name:"本话题组长"}).count(),1);
    assert.equal(await mobileList.locator(".mobile-agent-power").count(),2);
    await noOverflow(shell,".mobile-agents,.mobile-agent-card");
    await noDuplicateIds(shell);
    await save("成员卡片列表");
    await mobileList.locator(`[data-mobile-agent="${windowId}"] .mobile-agent-open`).click();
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
    const paneComposer=app.locator("#primary-panes .pane-composer");
    await checkKeyboard(paneComposer.getByRole("textbox"),"layout");
    await paneComposer.getByRole("button",{name:"引用成员",exact:true}).click();
    const paneRefs=app.getByRole("dialog",{name:"引用成员"});
    await paneRefs.getByRole("option",{name:/离线组长/}).click();
    assert.match(await paneComposer.getByRole("textbox").inputValue(),/^#离线组长 /);
    const panePosts=url=>url.pathname===`/api/windows/${windowId}/messages`;
    await paneComposer.locator('input[type="file"]').setInputFiles({name:"手机测试.png",mimeType:"image/png",buffer:image});
    await reconnectWithDraft(paneComposer,await paneComposer.getByRole("textbox").inputValue());
    await save("窗格-手机附件");
    const posted=page.waitForResponse(response=>panePosts(new URL(response.url()))&&response.request().method()==="POST");
    await paneComposer.getByRole("button",{name:"发送给此终端"}).click();
    const uploaded=await posted;
    assert.equal(uploaded.status(),200);
    const {id}=await uploaded.json();
    const saved=await page.request.get(`${base}/api/windows/${windowId}/messages/${id}/files/0`);
    assert.equal(saved.status(),200);
    assert.deepEqual(await saved.body(),image);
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
    await page.route(url=>/^\/api\/topics\/[^/]+\/chat$/.test(url.pathname),async route=>{
      if(route.request().method()!=="GET")return route.continue();
      const headers={...route.request().headers()};
      delete headers["if-none-match"];
      const response=await route.fetch({headers});
      const posts=await response.json();
      const post=posts.find(item=>item.text===message);
      if(post)post.attachments=[{name:"示例.md",key:"preview"}];
      return route.fulfill({json:posts});
    });
    await page.goto(base);
    const shell=page.locator("#topic-shell");
    await page.getByText(message,{exact:true}).waitFor();
    await page.locator(".office-room").waitFor();
    assert.equal(await page.locator(".mobile-agents").count(),0);
    const card=page.getByRole("region",{name:"确认试用范围"});
    await card.getByText("stage-two",{exact:true}).waitFor();
    await page.screenshot({path:path.join(screenshots,"1280x800-通用授权卡.png")});
    const decisionResult=page.waitForResponse(response=>response.url().endsWith("/confirmations/"+decision+"/decide")&&response.request().method()==="POST");
    await card.getByRole("button",{name:"本机试用",exact:true}).click();
    assert.equal((await (await decisionResult).json()).result.choiceId,"local");
    await card.getByText("用户已选择：本机试用",{exact:true}).waitFor();
    const toggle=page.locator("#toggle-inspector");
    const inspector=page.locator("#inspector-shell");
    const showAttachment=()=>page.locator(".chat-attachments").getByText("示例.md",{exact:true}).first().click();
    await page.route("**/attachments/preview?view=text",route=>route.fulfill({
      json:{kind:"text",path:"示例.md",content:"隔离附件"}
    }));
    assert.equal(await toggle.getAttribute("aria-expanded"),"false");
    await showAttachment();
    const back=inspector.getByRole("button",{name:"关闭附件预览",exact:true});
    await back.waitFor();
    assert.equal(await toggle.getAttribute("aria-expanded"),"true");
    assert.equal(await inspector.getByRole("button",{name:"关闭右侧抽屉",exact:true}).count(),1);
    await inspector.getByText("隔离附件",{exact:true}).waitFor();
    await page.screenshot({path:path.join(screenshots,"1280x800-附件预览.png")});
    await back.click();
    await inspector.getByRole("tab",{name:"文件",exact:true}).waitFor();
    await showAttachment();
    await back.waitFor();
    await inspector.getByRole("button",{name:"关闭右侧抽屉"}).click();
    await inspector.waitFor({state:"hidden"});
    assert.equal(await toggle.getAttribute("aria-expanded"),"false");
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
