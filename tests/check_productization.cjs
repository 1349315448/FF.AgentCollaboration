const assert=require("node:assert/strict");
const path=require("node:path");
const {chromium}=require("playwright");
const checkWorkstationEffects=require("./check_workstation_effects.cjs");
const [base,topic,...members]=process.argv.slice(2);

function near(actual, expected, tolerance=2) {
  assert(Math.abs(actual-expected)<tolerance,`Expected ${actual} within ${tolerance} of ${expected}`);
}

async function checkHeader(page) {
  assert.equal(await page.locator("header.topbar").count(),1);
  assert.equal(await page.locator(".workspace .workspace-context").count(),0);
  const geometry=await page.evaluate(()=>{
    const header=document.querySelector(".topbar"), bounds=header.getBoundingClientRect();
    const elements=["#project-collapse","#chat-anchor","#workspace-mode-switch","#open-settings","#toggle-inspector"];
    return {height:bounds.height,width:bounds.width,overflow:header.scrollWidth-header.clientWidth,
      stageTop:document.getElementById("workspace-stage").getBoundingClientRect().top,
      outside:elements.flatMap(selector=>{
        const box=header.querySelector(selector).getBoundingClientRect();
        return box.width>0 && box.left>=bounds.left && box.right<=bounds.right && box.top>=bounds.top && box.bottom<=bounds.bottom
          ? [] : [{selector,box:box.toJSON()}];
      })};
  });
  assert(geometry.height===40 && geometry.overflow<=0 && geometry.stageTop===40 && geometry.outside.length===0,JSON.stringify(geometry));
}

async function checkOfficeCamera(page,overview) {
  const room=overview.locator(".office-room"), canvas=overview.locator(".workstation-canvas");
  const controls=overview.getByRole("group",{name:"工位画布缩放"});
  const view=await canvas.boundingBox(), fitted=await room.boundingBox();
  const stage=()=>overview.evaluate(node=>[getComputedStyle(node).overflow,node.scrollLeft,node.scrollTop]);
  assert.deepEqual(await stage(),["hidden",0,0]);
  near(fitted.x+fitted.width/2,view.x+view.width/2);
  near(fitted.y+fitted.height/2,view.y+view.height/2);
  assert(fitted.width<=view.width && fitted.height<=view.height);

  const anchor={x:view.x+view.width*.66,y:view.y+view.height*.36};
  await page.mouse.move(anchor.x,anchor.y);
  await page.mouse.wheel(0,-140);
  await page.waitForFunction(width=>document.querySelector(".office-room").getBoundingClientRect().width>width+5,fitted.width);
  const zoomed=await room.boundingBox(), ratio=zoomed.width/fitted.width;
  near(zoomed.x,anchor.x+(fitted.x-anchor.x)*ratio);
  near(zoomed.y,anchor.y+(fitted.y-anchor.y)*ratio);
  await controls.getByRole("button",{name:"缩小工位画布"}).click();
  assert((await room.boundingBox()).width<zoomed.width);
  await controls.getByRole("button",{name:"适应画面"}).click();

  const blank={x:view.x+7,y:view.y+7};
  await page.mouse.move(blank.x,blank.y);
  assert.equal(await canvas.evaluate(node=>getComputedStyle(node).cursor),"grab");
  await page.mouse.down();
  await page.waitForFunction(()=>document.querySelector(".workstation-stage").dataset.panning==="true");
  assert.equal(await canvas.evaluate(node=>getComputedStyle(node).cursor),"grabbing");
  await page.mouse.move(blank.x+53,blank.y+34,{steps:5});
  await page.mouse.up();
  const panned=await room.boundingBox();
  near(panned.x,fitted.x+53);
  near(panned.y,fitted.y+34);
  near(panned.width,fitted.width);
  await overview.waitFor();
  assert.deepEqual(await stage(),["hidden",0,0]);
  const enlarge=controls.getByRole("button",{name:"放大工位画布"});
  for (let step=0;step<15 && await enlarge.isEnabled();step++) await enlarge.click();
  assert(await enlarge.isDisabled());
  assert.equal(await controls.locator("output").textContent(),"220%");
  assert.equal(await overview.getAttribute("data-details"),"true");
  await controls.getByRole("button",{name:"适应画面"}).click();
  const reset=await room.boundingBox();
  for (const key of ["x","y","width","height"]) near(reset[key],fitted[key]);
}

async function checkFocusMotion(page,overview,strip,card,working,idle,review,checkPreserved) {
  await page.emulateMedia({reducedMotion:"no-preference"});
  await page.evaluate(()=>{
    const animate=Element.prototype.animate;
    window.focusMotions=[];
    Element.prototype.animate=function(...args) {
      const motion=animate.apply(this,args);
      queueMicrotask(()=>{ if(motion.id==="workbench-focus") window.focusMotions.push(motion); });
      return motion;
    };
  });
  const paneRoot=id=>page.locator('#primary-panes > [data-window="'+id+'"]');
  const expectMotion=async (count,target,duration,transform)=>{
    await page.waitForFunction(size=>window.focusMotions.length===size,count);
    const result=await target.evaluate(node=>{
      const {effect}=window.focusMotions.at(-1), timing=effect.getTiming();
      const frames=effect.getKeyframes();
      return {target:effect.target===node,duration:timing.duration,easing:timing.easing,
        opacity:[frames[0].opacity,frames[1].opacity].map(Number),transform:frames[0].transform};
    });
    assert.deepEqual(result,{target:true,duration,easing:"cubic-bezier(0.22, 1, 0.36, 1)",opacity:[.25,1],transform});
  };
  const metrics=id=>page.evaluate(id=>{
    const pane=panes.get(id), {cols,rows,buffer,options}=pane.term;
    return {cols,rows,x:buffer.active.cursorX,y:buffer.active.cursorY,blink:options.cursorBlink,
      focused:document.activeElement?.closest("[data-window]")===pane.element,socket:pane.socket.readyState};
  },id);
  const waitEnd=()=>page.waitForFunction(()=>!document.getAnimations().some(animation=>animation.id==="workbench-focus"));

  await card(working).locator(".desk-bubble-open").click();
  await expectMotion(1,page.locator("#workstation-focus"),170,"translateY(4px)");
  await waitEnd();
  const first=await metrics(working);
  assert(first.cols>10 && first.rows>2 && first.focused && first.blink && first.socket===1);

  await strip.getByRole("button",{name:/@审核 Agent/}).press("Enter");
  await expectMotion(2,paneRoot(review),190,"translateY(6px)");
  const selectedTree=page.locator('.tree-agent[data-agent="'+review+'"]');
  assert.equal(await selectedTree.locator(".member-name").getAttribute("aria-current"),"page");
  await page.locator('.tree-agent[data-agent="'+idle+'"] .member-name').click();
  await expectMotion(3,paneRoot(idle),190,"translateY(6px)");
  await waitEnd();
  assert.equal(await paneRoot(idle).evaluate(node=>getComputedStyle(node).transform),"none");
  assert((await metrics(idle)).focused);

  await strip.getByRole("button",{name:/@协调 Agent/}).click();
  await expectMotion(4,paneRoot(working),190,"translateY(6px)");
  await waitEnd();
  assert.deepEqual(await metrics(working),first);
  assert(await checkPreserved());
  await page.keyboard.press("Alt+Escape");
  await expectMotion(5,overview,170,"scale(0.985)");
  await waitEnd();

  await page.emulateMedia({reducedMotion:"reduce"});
  await card(working).locator(".desk-bubble-open").click();
  await paneRoot(working).waitFor();
  await strip.getByRole("button",{name:/@审核 Agent/}).click();
  await paneRoot(review).waitFor();
  await page.keyboard.press("Alt+Escape");
  await overview.waitFor();
  assert.equal(await page.evaluate(()=>window.focusMotions.length),5);
  assert(await checkPreserved());
}

async function checkWorkstations(page, context, settings) {
  const controls=context.getByRole("group",{name:"工作区布局"});
  const workspace=controls.getByRole("button",{name:"工位模式",exact:true});
  const multi=controls.getByRole("button",{name:"多窗口",exact:true});
  const overview=page.getByRole("region",{name:"工位总览",exact:true});
  const chat=page.getByRole("region",{name:"小组群聊"});
  const strip=page.getByRole("navigation",{name:"工位切换"});
  const terminal=page.locator("#primary-panes");
  const card=id=>overview.locator('[data-workstation="'+id+'"]');
  const open=id=>card(id).locator(".workstation-open").click();
  const screenshot=async name=>{
    const directory=process.env.FF_PRODUCTIZATION_SHOTS??
      (name.endsWith("office-floorplan")?process.env.FF_WORKSTATION_FX_SHOTS:undefined);
    if (directory) await page.screenshot({path:path.join(directory,name+".png")});
  };
  const [working, idle, offline, attention, review, danger]=members;
  assert.deepEqual(await controls.getByRole("button").allTextContents(),["工位模式","多窗口"]);
  assert.equal(await workspace.getAttribute("aria-pressed"),"true");
  assert((await chat.boundingBox()).x<(await overview.boundingBox()).x);
  const room=overview.locator(".office-room");
  const banks=room.locator(":scope > .office-banks > .office-bank");
  assert.equal(await banks.count(),2);
  assert.deepEqual(await banks.evaluateAll(nodes=>nodes.map(bank=>{
    const wall=bank.querySelector(".office-bank-wall .office-wall-right").getBBox();
    const cubicles=[...bank.querySelectorAll(".workstation-cubicle")];
    return [bank.querySelectorAll(".office-bank-wall").length,wall.x,wall.width,
      cubicles.map(card=>[card.offsetLeft,card.offsetTop,card.querySelector(".office-wall-left").getAttribute("points")])];
  })),Array.from({length:2},()=>[1,150,504,[0,1,2].map(slot=>[slot*168,slot*84,"150,74 14,142 14,84 150,16"])]));
  assert.deepEqual(await banks.evaluateAll(([back,front])=>[back.offsetLeft-front.offsetLeft,front.offsetTop-back.offsetTop]),[224,112]);
  assert.equal(await room.locator(".office-pad-top").count(),0);
  const visitor=room.getByRole("region",{name:"外部协作者"}).locator(".office-banks[data-visitor=true]");
  assert.equal(await visitor.count(),1);
  assert(await visitor.locator(".office-wall-cap").first().evaluate(node=>{
    const style=getComputedStyle(node);
    return style.getPropertyValue("--partition-cap").trim()===style.getPropertyValue("--office-visitor-cap").trim();
  }));
  const visitors=overview.getByRole("region",{name:"外部协作者"});
  await visitors.locator(".desk-bubble-open").filter({hasText:"外部 Agent"}).waitFor();
  await visitors.locator(".desk-bubble-open").filter({hasText:"借调 Agent"}).waitFor();
  assert.equal(await visitors.locator(".workstation-power").count(),0);
  assert.equal(await card(working).locator("[data-leader-badge]").count(),1);
  assert.match(await card(working).locator(".desk-bubble-open").getAttribute("aria-label"),/聚焦.*组长/);
  assert.equal(await room.locator(".cubicle-nameplate,.office-wall-plaque-shadow,.desk-signal").count(),0);
  for (const [id,state] of [[working,"working"],[idle,"idle"],[offline,"offline"],[attention,"attention"],[review,"review"],[danger,"danger"]]) {
    assert.equal(await card(id).getAttribute("data-supervision"),state);
    assert.equal(await card(id).locator(".office-desk-top,.office-drawer,.desk-monitor,.office-chair").count(),4);
    assert.equal(await card(id).evaluate(node=>getComputedStyle(node).borderTopWidth),"0px");
    const bubble=card(id).locator(".desk-bubble");
    assert(await bubble.evaluate(node=>new DOMMatrixReadOnly(getComputedStyle(node).transform).b===0));
    assert.equal(await bubble.locator(".workstation-power").count(),1);
    assert(await bubble.evaluate(node=>getComputedStyle(node,"::after").content!=="none"));
    const led=card(id).locator(".monitor-led");
    assert.equal(await led.getAttribute("cx"),"243");
    assert.equal(await led.getAttribute("cy"),"128");
  }
  assert.equal(await card(offline).locator(".office-chair").getAttribute("data-away"),"true");
  assert.equal(await card(danger).locator(".desk-badge").textContent(),"待核对");
  assert(await card(working).locator(".desk-detail").isHidden());
  await card(working).locator(".desk-bubble-open").hover();
  await card(working).locator(".desk-detail").waitFor();
  assert.equal(await card(working).locator(".desk-quota").innerText(),"82%");
  assert.equal(await card(working).locator(".desk-model").innerText(),"gpt-5.3-codex");
  const power=await card(working).locator(".workstation-power").boundingBox();
  const workingLed=await card(working).locator(".monitor-led").boundingBox();
  assert(power.y+power.height<workingLed.y);
  await checkOfficeCamera(page,overview);
  const zoom=overview.getByRole("group",{name:"工位画布缩放"});
  await zoom.getByRole("button",{name:"缩小工位画布"}).click();
  await zoom.getByRole("button",{name:"缩小工位画布"}).click();
  assert(Math.abs(parseInt(await zoom.locator("output").textContent())-60)<=4);
  assert((await card(working).locator(".desk-name").boundingBox()).height>=12);
  for (const id of members) {
    assert(await card(id).locator(".desk-bubble-open").evaluate(node=>{
      const rect=node.getBoundingClientRect();
      return node.contains(document.elementFromPoint(rect.x+rect.width/2,rect.y+rect.height/2));
    }));
  }
  await zoom.getByRole("button",{name:"适应画面"}).click();

  await card(offline).locator(".desk-bubble-open").hover();
  await card(offline).getByRole("button",{name:"更多工位操作"}).click();
  await card(offline).getByRole("button",{name:"会话记录",exact:true}).click();
  await page.locator("#pane-session-dialog[open]").getByRole("tab",{name:"会话管理",exact:true,selected:true}).waitFor();
  await page.keyboard.press("Escape");
  await card(offline).locator(".desk-bubble-open").hover();
  await card(offline).getByRole("button",{name:"更多工位操作"}).click();
  await card(offline).getByRole("button",{name:"Agent 设置",exact:true}).click();
  await page.locator("#pane-session-dialog[open]").getByLabel("Agent 名称").waitFor();
  await page.keyboard.press("Escape");
  assert(await overview.isVisible());
  await page.route("**/api/windows/"+offline+"/start",route=>route.fulfill({status:204}));
  const [started]=await Promise.all([
    page.waitForResponse(response=>response.url().endsWith("/api/windows/"+offline+"/start")),
    card(offline).getByRole("button",{name:/打开终端/}).click()
  ]);
  assert(started.ok());
  assert(await overview.isVisible());
  await page.route("**/api/windows/"+idle+"/stop",route=>route.fulfill({status:204}));
  const [stopped]=await Promise.all([
    page.waitForResponse(response=>response.url().endsWith("/api/windows/"+idle+"/stop")),
    card(idle).getByRole("button",{name:/关闭终端/}).click()
  ]);
  assert(stopped.ok() && await overview.isVisible());
  await page.waitForFunction(ids=>ids.every(id=>panes.get(id)?.socket?.readyState===WebSocket.OPEN),members.filter(id=>id!==offline));
  await page.evaluate(ids=>{
    window.workstationTerminals=ids.map(id=>({term:panes.get(id).term,socket:panes.get(id).socket}));
    for (const [index,{term,socket}] of window.workstationTerminals.entries()) {
      if (!socket) continue;
      term.write("\u001b[36m$\u001b[0m  git status --short\r\n");
      term.write([" M web/src/runtime/layout.js","  分支已同步","", "  等待权限确认","  实现完成，结果已回传","  有一条消息送达待核对"][index]+"\r\n");
    }
  },members);
  const checkPreserved=()=>page.evaluate(ids=>ids.every((id,index)=>{
    const current=panes.get(id), before=window.workstationTerminals[index];
    return current?.term===before.term && current?.socket===before.socket;
  }),members);
  const project=page.locator(".project-button[data-selected=true]");
  const topicRow=page.locator('.topic-choice[data-topic="'+topic+'"]');
  const selectedRail=page.locator('.tree-agent[data-agent="'+working+'"]');
  const fill=node=>node.evaluate(el=>getComputedStyle(el).backgroundColor);
  for (const mode of ["dark","light"]) {
    await page.locator("#open-settings").click();
    await settings.getByLabel("主题模式").selectOption(mode);
    await page.keyboard.press("Escape");
    assert.equal(await page.locator("html").getAttribute("data-theme"),mode);
    await workspace.click();
    await overview.waitFor();
    const ledColor=id=>card(id).locator(".monitor-led").evaluate(node=>getComputedStyle(node).fill);
    assert.equal(await ledColor(working),mode==="light"?"rgb(37, 99, 235)":"rgb(96, 165, 250)");
    assert.equal(await ledColor(idle),mode==="light"?"rgb(5, 150, 105)":"rgb(16, 185, 129)");
    await page.mouse.move(0,0);
    assert.equal(await fill(project),"rgba(0, 0, 0, 0)");
    assert.equal(await topicRow.getAttribute("data-selection"),"current");
    assert.equal(await topicRow.evaluate(node=>getComputedStyle(node).boxShadow),"none");
    const topicFill=await fill(topicRow);
    await screenshot(mode+"-office-floorplan");
    await card(working).locator(".desk-bubble-open").hover();
    await card(working).locator(".desk-detail").waitFor();
    await screenshot(mode+"-desk-detail");
    await card(working).locator(".desk-bubble-open").click();
    await terminal.locator('[data-window="'+working+'"]').waitFor();
    assert.equal(await topicRow.getAttribute("data-selection"),"context");
    assert.equal(await selectedRail.getAttribute("data-selection"),"current");
    assert.equal(await fill(selectedRail),topicFill);
    assert.notEqual(await fill(topicRow),topicFill);
    assert.equal(await selectedRail.evaluate(node=>getComputedStyle(node).borderRadius),"6px");
    const selectedChip=strip.getByRole("button",{name:/@协调 Agent/});
    assert.equal(await selectedChip.getAttribute("aria-current"),"true");
    assert.equal(await fill(selectedChip),topicFill);
    assert.equal(await fill(workspace),topicFill);
    assert.equal(await selectedChip.evaluate(node=>getComputedStyle(node).borderTopWidth),"0px");
    assert.equal((await strip.boundingBox()).height,32);
    assert(await terminal.evaluate(node=>{
      const pane=node.querySelector(".pane"), bounds=pane.getBoundingClientRect(), header=pane.querySelector(".pane-header");
      const style=getComputedStyle(pane);
      return getComputedStyle(node).padding==="0px" && style.borderTopWidth==="0px" && style.boxShadow==="none" &&
        header.offsetHeight<=30 && bounds.left===node.getBoundingClientRect().left;
    }));
    assert.equal(await strip.getByRole("button",{name:/联系 @外部 Agent/}).count(),1);
    assert(await chat.isVisible());
    await page.waitForFunction(()=>document.activeElement?.closest(".xterm")!==null);
    await page.keyboard.press("Escape");
    assert(await strip.isVisible(),"xterm must keep its native Escape");
    await page.mouse.move(0,0);
    await screenshot(mode+"-workstation-focus");
    const input=terminal.getByRole("textbox",{name:"发送给当前 CLI"});
    await terminal.getByRole("button",{name:"表情",exact:true}).click();
    const emojis=terminal.locator(".chat-emojis");
    await emojis.waitFor();
    await input.press("Escape");
    await emojis.waitFor({state:"hidden"});
    assert(await strip.isVisible());
    await input.fill("当前 Agent 的终端草稿");
    await strip.getByRole("button",{name:/@审核 Agent/}).click();
    await terminal.locator('[data-window="'+review+'"]').waitFor();
    await strip.getByRole("button",{name:/@协调 Agent/}).click();
    assert.equal(await input.inputValue(),"当前 Agent 的终端草稿");
    await input.fill("");
    await input.press("Escape");
    await overview.waitFor();
    await open(attention);
    await page.keyboard.press("Alt+Escape");
    await overview.waitFor();
    assert(await checkPreserved());
    await multi.click();
    const tiles=page.locator("#panes > .pane:not([hidden])");
    await page.waitForFunction(count=>document.querySelectorAll("#panes > .pane:not([hidden])").length===count,members.length);
    await tiles.first().waitFor();
    assert(await chat.isVisible());
    assert.equal(await page.locator("#panes").evaluate(node=>getComputedStyle(node).gap),"8px");
    assert.equal(await page.locator("#panes").evaluate(node=>getComputedStyle(node).padding),"8px");
    assert(await tiles.evaluateAll(nodes=>nodes.every(pane=>{
      const style=getComputedStyle(pane), head=pane.querySelector(".pane-header"), panel=pane.querySelector(".pane-input-panel");
      return style.borderRadius==="8px" && style.borderTopWidth==="1px" &&
        getComputedStyle(head,"::before").content==="none" && getComputedStyle(head).borderBottomWidth==="0px" &&
        getComputedStyle(panel).borderTopWidth==="1px" && getComputedStyle(panel.querySelector(".terminal-toolbar")).borderTopWidth==="0px" &&
        panel.querySelector(".pane-composer") && panel.querySelector(".terminal-toolbar").getBoundingClientRect().height===28;
    })));
    assert(await checkPreserved());
    assert(await page.evaluate(id=>panes.get(id).term.buffer.active.getLine(0).translateToString().includes("git status"),working));
    assert(await page.evaluate(([ids,mode])=>ids.every(id=>panes.get(id).term.options.theme.background===(mode==="light"?"#f4f7fa":"#0d1016")), [members,mode]));
    await screenshot(mode+"-tiles-clean");
    await context.getByRole("button",{name:"收起群聊",exact:true}).click();
    assert(await chat.isHidden());
    await context.getByRole("button",{name:"展开群聊",exact:true}).click();
    assert(await chat.isVisible());
    await workspace.click();
    await overview.waitFor();
  }
  await checkFocusMotion(page,overview,strip,card,working,idle,review,checkPreserved);
  const divider=page.getByRole("separator",{name:"调整群聊宽度"});
  const before=(await chat.boundingBox()).width;
  await divider.press("ArrowRight");
  assert((await chat.boundingBox()).width>before);
  await divider.press("ArrowLeft");
  assert(await checkPreserved());

  await page.setViewportSize({width:900,height:800});
  assert(await chat.isVisible());
  assert(await overview.isVisible());
  await page.setViewportSize({width:899,height:800});
  await checkHeader(page);
  const surface=context.getByRole("group",{name:"工作区内容"});
  await surface.getByRole("button",{name:"群聊",exact:true}).click();
  assert(await chat.isVisible() && await overview.isHidden());
  await surface.getByRole("button",{name:"工位",exact:true}).click();
  assert(await overview.isVisible() && await chat.isHidden());
  await open(idle);
  assert(await terminal.isVisible());
  await page.keyboard.press("Alt+Escape");
  assert(await overview.isVisible());
  await multi.click();
  await surface.getByRole("button",{name:"终端",exact:true}).waitFor();
  assert(await page.locator("#panes").isVisible() && await chat.isHidden());
  assert(await checkPreserved());
  assert(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth));
  await page.setViewportSize({width:320,height:680});
  await checkHeader(page);
  await surface.getByRole("button",{name:"群聊",exact:true}).click();
  assert(await chat.isVisible());
  await surface.getByRole("button",{name:"终端",exact:true}).click();
  assert(await terminal.isHidden() && await page.locator("#panes").isVisible());
  console.log("PASS six workstations, federation/loan section, shared actions, both themes and six views, grouped pane input, chat width/toggle/900px, focus shortcuts, persistent terminal/socket");
}

async function verify() {
  const browser=await chromium.launch({executablePath:process.env.CHROME_PATH});
  try {
    const page=await browser.newPage({viewport:{width:1760,height:1240},reducedMotion:"reduce",colorScheme:"dark"});
    page.setDefaultTimeout(8500);
    const errors=[];
    const extraId="d".repeat(32);
    const checkPlatformActivity=process.env.FF_CHECK_PLATFORM_ACTIVITY==="1";
    let platformWorking=true;
    let testOfficeExtension=false;
    page.on("pageerror",error=>errors.push(error.message));
    await page.addInitScript(require("./workbench_events.cjs"));
    await page.addInitScript(({topic,project})=>{
      const key=project.startsWith("/")?project:project.toLowerCase().replaceAll("/","\\");
      localStorage.setItem("lx.agent.workbench.selectedTopic."+key,topic);
    },{topic,project:process.env.FF_PRODUCTIZATION_FIXTURE});
    await page.route(url=>url.pathname==="/api/state",async route=>{
      const response=await route.fetch(),data=await response.json();
      for (const view of data.windows.filter(view=>members.includes(view.agent.id))) {
        const position=members.indexOf(view.agent.id);
        view.agent.online=position!==2;
        view.terminal=view.agent.online?view.agent.id:null;
        view.activity=["working","idle","offline","waiting","idle","idle"][position];
        view.agent.model="gpt-5.3-codex";
        if (checkPlatformActivity && position<2) {
          view.effectiveTerminalMode=position===0 ? "platform" : "native";
          view.activity=position===1 || platformWorking ? "working" : "idle";
          view.platformStatus=position===0 ? {phase:platformWorking ? "working" : null,toolCount:0,used:0,size:0} : null;
          view.inputReady=true;
        }
        if (process.env.FF_CHECK_TERMINAL_MODES === "1") {
          view.agent.terminalMode="platform";
          view.effectiveTerminalMode="native";
          view.terminalFallbackReason="当前 CLI 未能完成平台终端协议握手";
        }
        if (position===4) view.inbox.push({id:"fixture-reply",text:"实现结果已回传",from:"实现 Agent",files:[],state:"pending",replyTo:"client-task"});
        if (position===5) view.inbox.push({id:"fixture-uncertain",text:"有一条消息待核对",from:"协调 Agent",files:[],state:"delivery_uncertain"});
      }
      if (testOfficeExtension) {
        const sample=data.windows.find(view=>view.agent.id===members[0]);
        data.windows.push({agent:{...sample.agent,id:extraId,name:"扩展工位",online:false,isLeader:false},activity:"offline",inbox:[]});
      }
      await route.fulfill({response,json:data});
    });
    await page.route("**/api/quota/codex",route=>route.fulfill({json:{supported:true,primary:{remainingPercent:82}}}));
    await page.routeWebSocket(/\/api\/windows\/[^/]+\/terminal/,socket=>{
      socket.send(JSON.stringify({cols:80,rows:24,replayThrough:checkPlatformActivity ? 1 : 0}));
      if (checkPlatformActivity) {
        const revision=Buffer.alloc(8);
        revision.writeBigUInt64LE(1n);
        socket.send(Buffer.concat([revision,Buffer.from("\x1b[?2004h› ")]));
      }
    });
    await page.goto(base);
    if (checkPlatformActivity) {
      const [platform,native]=members;
      const card=id=>page.locator('[data-workstation="'+id+'"]');
      await card(platform).waitFor();
      // The native desk going idle proves xterm replay has been applied before checking the platform desk.
      await page.waitForFunction(id=>{
        window.fixtureRefresh();
        return document.querySelector('[data-workstation="'+id+'"]')?.dataset.supervision==="idle";
      },native,{polling:150});
      assert.equal(await card(platform).getAttribute("data-supervision"),"working");
      assert.equal(await card(platform).locator(".cubicle-scene").getAttribute("data-pose"),"typing");
      platformWorking=false;
      await page.evaluate(()=>window.fixtureRefresh());
      await card(platform).and(page.locator('[data-supervision="idle"]')).locator('.cubicle-scene[data-pose="phone"]').waitFor();
      assert.deepEqual(errors,[]);
      console.log("PASS platform desk follows the protocol while native desk follows the idle xterm prompt");
      return;
    }
    if (process.env.FF_CHECK_TERMINAL_MODES === "1") {
      await page.locator(".workstation-open").first().click();
      await page.locator('.workstation-add-agent[aria-label="添加 Agent"]:visible').first().click();
      const mode=page.locator("#agent-terminal-mode");
      const engine=id=>page.locator('#agent-engine input[value="'+id+'"]');
      await page.waitForFunction(()=>document.querySelector("#agent-terminal-mode").options.length===2);
      assert.equal(await mode.inputValue(),"native");
      assert.equal(await mode.isEnabled(),true);
      await mode.selectOption("platform");
      await engine("dsh").check();
      await page.waitForFunction(()=>document.querySelector("#agent-terminal-mode option[value=native]").disabled);
      assert.equal(await mode.inputValue(),"platform");
      await engine("cursor").check();
      await page.waitForFunction(()=>document.querySelector("#agent-terminal-mode option[value=platform]").disabled);
      assert.equal(await mode.inputValue(),"native");
      await page.locator("#new-dialog").getByRole("button",{name:"关闭",exact:true}).click();
      await page.locator(".terminal-fallback:visible").first().click();
      await page.locator("#config-retry-platform").waitFor({state:"visible"});
      assert.match(await page.locator("#config-terminal-status").textContent(),/握手/);
      const config=page.locator("#config-terminal-mode");
      await config.waitFor();
      assert.equal(await config.inputValue(),"platform");
      await config.selectOption("native");
      assert.match(await page.locator("#config-save").textContent(),/重启/);
      assert.deepEqual(errors,[]);
      console.log("PASS terminal mode in create and settings, capability locks and live restart hint",base);
      return;
    }
    if (process.env.FF_CHECK_QUOTA === "1") {
      let reads=0;
      await page.route("**/api/quota/codex?refresh=1",route=>{
        reads++;
        return route.fulfill({json:{supported:true,checkedAt:"2026-12-03T02:00:00Z",
          primary:{remainingPercent:85,windowDurationMins:300,resetsAt:1796263200},
          secondary:{remainingPercent:92,windowDurationMins:10080},credits:{balance:"1200"}}});
      });
      const pane=page.locator(".pane-quota").first();
      const card=page.locator(".desk-quota").first();
      await card.filter({hasText:"82%"}).waitFor({state:"visible"});
      await card.click();
      await page.waitForFunction(()=>document.querySelector(".pane-quota")?.textContent==="5h 85% / 周 92% · 1200 点");
      assert.equal(await card.textContent(),await pane.textContent());
      assert.equal(await card.getAttribute("title"),await pane.getAttribute("title"));
      for (const detail of ["重置","查询时间","剩余点数 1200","点击刷新"]) assert.ok((await pane.getAttribute("title")).includes(detail));
      assert.equal(await pane.evaluate(el=>getComputedStyle(el).fontVariantNumeric),"tabular-nums");
      assert.equal(reads,1);
      assert.deepEqual(errors,[]);
      console.log("PASS compact quota, shared refresh and full tooltip in pane and workstation",base);
      return;
    }
    const tree=page.locator('[data-nav-topic="'+topic+'"]');
    await tree.locator(".topic-label").press("Enter");
    const context=page.locator(".workspace-context");
    await context.getByText("产品联调",{exact:true}).waitFor();
    await page.waitForFunction(()=>!document.getElementById("workspace-stage").inert);
    await checkHeader(page);
    assert.equal((await page.locator(".project-sidebar").boundingBox()).y,40);
    assert.match(await context.innerText(),/在线/);
    const teamProposal=page.getByRole("dialog",{name:"团队组建确认"});
    await page.locator(".topbar").getByRole("button",{name:"团队提案",exact:true}).click();
    await teamProposal.getByText("其他小组的待审提案",{exact:true}).waitFor();
    await teamProposal.getByRole("button",{name:"关闭团队提案",exact:true}).click();
    assert(await context.getByText("产品联调",{exact:true}).isVisible());

    const openSettings=page.locator("#open-settings");
    await openSettings.click();
    const settings=page.getByRole("dialog",{name:"工作台设置"});
    const choices=settings.getByRole("navigation",{name:"设置分类"});
    const categories=["常规","协作连接","CLI 引擎","MCP 管理","Skills 管理","快捷键"];
    assert.deepEqual(await choices.getByRole("button").allTextContents(),categories);
    for (const [index,category] of categories.entries()) {
      const button=choices.getByRole("button",{name:category,exact:true});
      await button.click();
      await settings.locator("#settings-section-"+["general","connection","engines","mcps","skills","shortcuts"][index]).waitFor();
      assert.equal(await button.getAttribute("aria-pressed"),"true");
      if (category==="Skills 管理") await settings.getByRole("region",{name:category}).waitFor();
    }
    await choices.getByRole("button",{name:"MCP 管理",exact:true}).click();
    const mcps=settings.getByRole("region",{name:"MCP 管理"});
    await mcps.getByRole("button",{name:"导入 JSON"}).click();
    const json=mcps.locator("textarea");
    await json.fill("{invalid");
    await mcps.getByRole("button",{name:"确认导入"}).click();
    await mcps.getByRole("alert").waitFor();
    assert.equal(await mcps.getByRole("alert").innerText(),"请检查 mcpServers JSON 格式");
    assert.equal(await json.getAttribute("aria-invalid"),"true");
    await json.fill('{"mcpServers":{}}');
    assert.equal(await json.getAttribute("aria-invalid"),"false");
    await mcps.getByRole("button",{name:"返回列表"}).click();
    await page.keyboard.press("Escape");

    const project=page.locator(".project-button[data-selected=true]");
    await project.click({button:"right"});
    const projectMenu=project.getByRole("dialog",{name:/项目操作/});
    await projectMenu.getByRole("button",{name:"项目设置"}).click();
    const projectSettings=page.getByRole("dialog",{name:"项目设置"});
    assert.equal(await projectSettings.getByLabel("项目路径").inputValue(),process.env.FF_PRODUCTIZATION_FIXTURE);
    await projectSettings.getByLabel(/项目知识库/).waitFor();
    await projectSettings.getByRole("button",{name:"取消",exact:true}).click();

    const topicRow=tree.locator(".topic-choice[data-topic='"+topic+"']");
    await topicRow.hover();
    await topicRow.getByRole("button",{name:"产品联调的操作"}).click();
    await topicRow.getByRole("dialog",{name:"产品联调的操作"}).getByRole("button",{name:"小组设置"}).click();
    const groupSettings=page.locator("#topic-dialog");
    assert.equal(await groupSettings.locator("#topic-name").inputValue(),"产品联调");
    await page.keyboard.press("Escape");
    await context.getByRole("button",{name:"产品联调的操作"}).click();
    await context.getByRole("button",{name:"协作管理",exact:true}).click();
    const shared=page.getByRole("dialog",{name:"小组合作"});
    await shared.getByRole("button",{name:"协作用户",exact:true}).click();
    await shared.getByRole("button",{name:/协作联系人/}).waitFor();
    await shared.getByRole("button",{name:"关闭小组合作"}).click();

    const flat=tree.locator(":scope > .tree-members");
    assert.equal(await flat.locator("details").count(),0);
    assert.equal(await flat.locator(":scope > li > .tree-agent").count(),members.length);
    for (const label of ["外部 Agent","协作联系人","借调 Agent"]) {
      await flat.locator(":scope > li:not(.tree-cooperation-section)").getByRole("button",{name:new RegExp("@"+label)}).first().waitFor();
    }
    await flat.locator(".tree-cooperation-section").getByRole("button",{name:/协作组成员/}).waitFor();
    const partner=flat.locator(".tree-cooperation-section").getByRole("button",{name:/协作方.*本机/}).first();
    await partner.hover();
    await flat.getByRole("button",{name:/解除与协作方/}).waitFor();

    const opened=tree.locator('.tree-agent[data-agent="'+members[1]+'"]');
    await opened.click({button:"right"});
    await opened.getByRole("button",{name:"Agent 设置",exact:true}).click();
    const agentSettings=page.locator("#pane-session-dialog");
    assert.equal(await agentSettings.getByLabel("Agent 名称").inputValue(),"实现 Agent");
    await agentSettings.getByRole("tab",{name:"会话管理"}).waitFor();
    await agentSettings.getByRole("button",{name:"外部协作权限"}).waitFor();
    await page.keyboard.press("Escape");

    await checkWorkstations(page,context,settings);
    await page.setViewportSize({width:1760,height:1240});
    await checkWorkstationEffects(page,{base,topic,members});
    testOfficeExtension=true;
    await page.evaluate(()=>refresh());
    const expanded=page.locator(".office-room > .office-banks > .office-bank");
    assert.deepEqual(await expanded.evaluateAll(nodes=>nodes.map(bank=>bank.querySelectorAll(".workstation-cubicle").length)),[3,3,1]);
    assert.equal(await expanded.last().locator('[data-workstation="'+extraId+'"]').count(),1);
    await checkOfficeCamera(page,page.getByRole("region",{name:"工位总览",exact:true}));
    testOfficeExtension=false;
    await page.evaluate(()=>refresh());
    console.log("PASS shared 3+3 diagonally joined desks, purple visitor rows, seventh desk in fitted third row, zoom/drag/reset without scrolling");
    const chat=page.getByRole("region",{name:"小组群聊"});
    const messages=chat.getByRole("textbox",{name:"群聊消息"});
    await flat.locator(".tree-cooperation-section").getByRole("button",{name:/协作组成员/}).click();
    await chat.getByRole("group",{name:"发送目标"}).getByText("@协作方/协作组成员",{exact:true}).waitFor();
    assert.match(await messages.inputValue(),/@协作方\/协作组成员/);
    await messages.fill("");

    await page.locator("#toggle-inspector").click();
    const inspector=page.locator("#inspector-shell");
    assert.equal((await inspector.boundingBox()).y,40);
    const tabs=inspector.getByRole("tablist",{name:"右侧视图"});
    assert.deepEqual(await tabs.getByRole("tab").allTextContents(),["文件","变更","文档","知识库"]);
    for (const label of ["变更","文档","知识库","文件"]) {
      const tab=tabs.getByRole("tab",{name:label,exact:true});
      await tab.click();
      assert.equal(await tab.getAttribute("aria-selected"),"true");
    }
    const before=(await inspector.boundingBox()).width;
    await inspector.getByRole("button",{name:"宽屏展开"}).click();
    await page.waitForFunction(()=>layout.agentInspectorRatio===.55);
    assert((await inspector.boundingBox()).width>before+100);
    await inspector.getByRole("button",{name:"标准宽度"}).click();
    await page.waitForFunction(()=>layout.agentInspectorRatio===.32);

    const files=inspector.getByRole("navigation",{name:"项目文件"});
    const folder=files.getByRole("button",{name:"docs",exact:true});
    await folder.click();
    await files.getByRole("button",{name:"plan.md",exact:true}).click();
    await inspector.getByRole("tab",{name:"plan.md"}).waitFor();
    const search=files.getByRole("searchbox");
    await search.fill("plan");
    await messages.fill("验收附件");
    const upload=chat.locator('.chat-composer input[type="file"]');
    const png=Buffer.from(await page.evaluate(()=>{
      const canvas=document.createElement("canvas");
      canvas.width=1600; canvas.height=1400;
      const context=canvas.getContext("2d");
      context.fillStyle="steelblue"; context.fillRect(90,180,580,1040);
      context.fillStyle="goldenrod"; context.fillRect(930,180,580,1040);
      context.strokeStyle="white"; context.font="24px sans-serif"; context.fillStyle="white";
      for (let y=260;y<1220;y+=100) {
        context.beginPath(); context.moveTo(110,y); context.lineTo(645,y); context.moveTo(950,y); context.lineTo(1490,y); context.stroke();
        context.fillText(String(y),120,y+28);
      }
      return canvas.toDataURL().split(",")[1];
    }),"base64");
    await upload.setInputFiles([
      {name:"note.md",mimeType:"text/markdown",buffer:Buffer.from("# Temporary attachment fixture\n")},
      {name:"diagram.png",mimeType:"image/png",buffer:png}
    ]);
    const [posted]=await Promise.all([
      page.waitForResponse(response=>response.request().method()==="POST" && new URL(response.url()).pathname==="/api/topics/"+topic+"/chat"),
      chat.getByRole("button",{name:"发送",exact:true}).click()
    ]);
    assert(posted.ok(),await posted.text());
    await chat.getByRole("button",{name:"note.md",exact:true}).click();
    await inspector.getByText("Temporary attachment fixture",{exact:true}).waitFor();
    assert(await files.isHidden());
    await inspector.getByRole("button",{name:"关闭附件预览"}).click();
    assert.equal(await search.inputValue(),"plan");
    await search.fill("");
    assert.equal(await folder.getAttribute("aria-expanded"),"true");
    assert.equal(await inspector.getByRole("tab",{name:"plan.md"}).getAttribute("aria-selected"),"true");
    await tree.locator('.tree-agent[data-agent="'+members[0]+'"] .member-name').click();
    await page.locator('#primary-panes [data-window="'+members[0]+'"]').waitFor();
    const attachment=chat.getByRole("button",{name:"预览 diagram.png",exact:true});
    await attachment.click();
    await inspector.getByRole("img",{name:/diagram\.png/}).waitFor();
    await page.waitForFunction(()=>document.querySelector("#inspector-content .image-box img")?.naturalWidth===1600);
    const imageCanvas=inspector.locator(".image-canvas"), image=inspector.locator(".image-box img");
    const color=node=>node.evaluate(el=>getComputedStyle(el).color);
    await page.locator("#open-settings").click();
    const theme=settings.getByLabel("主题模式");
    await theme.selectOption("light");
    await page.keyboard.press("Escape");
    const take=async name=>{
      if(process.env.FF_PRODUCTIZATION_SHOTS) await page.screenshot({path:path.join(process.env.FF_PRODUCTIZATION_SHOTS,name+".png")});
    };
    await take("light-inspector-image");
    await page.locator("#open-settings").click();
    await theme.selectOption("dark");
    await page.keyboard.press("Escape");
    const checker=await imageCanvas.evaluate(node=>getComputedStyle(node).backgroundImage);
    assert.match(checker,/rgb\(28, 32, 42\)/);
    assert.match(checker,/rgb\(32, 36, 46\)/);
    const download=inspector.getByRole("link",{name:"下载附件",exact:true});
    assert.equal(await color(download),"rgb(88, 166, 255)");
    assert.equal(await color(chat.getByRole("button",{name:"立即查看",exact:true}).first()),await color(download));
    assert.equal(await color(chat.getByRole("link",{name:"立即下载",exact:true}).first()),await color(download));
    const attachmentRow=inspector.getByRole("navigation",{name:"本条消息的附件"}).getByRole("button",{name:"diagram.png"});
    assert.equal(await attachmentRow.getAttribute("aria-current"),"page");
    assert.equal(await attachmentRow.evaluate(node=>getComputedStyle(node).backgroundColor),"rgba(88, 166, 255, 0.16)");
    await take("dark-inspector-image");
    const imageViewport=await imageCanvas.boundingBox();
    const fitted=await image.boundingBox();
    assert(fitted.width<=imageViewport.width+1 && fitted.height<=imageViewport.height+1);
    assert.equal(await image.getAttribute("draggable"),"false");
    await inspector.getByRole("button",{name:"100%",exact:true}).click();
    const zoomed=await image.boundingBox();
    const x=imageViewport.x+imageViewport.width/2, y=imageViewport.y+imageViewport.height/2;
    assert(zoomed.width>imageViewport.width && zoomed.height>imageViewport.height);
    assert.equal(await imageCanvas.evaluate(node=>getComputedStyle(node).cursor),"grab");
    await page.mouse.move(x,y);
    await page.mouse.down();
    await page.waitForFunction(()=>document.querySelector("#inspector-content .image-canvas").dataset.dragging==="true");
    assert.equal(await imageCanvas.evaluate(node=>getComputedStyle(node).cursor),"grabbing");
    await page.mouse.move(x+70,y+45,{steps:5});
    await page.mouse.up();
    const panned=await image.boundingBox();
    near(panned.x,zoomed.x+70);
    near(panned.y,zoomed.y+45);
    assert.deepEqual(await imageCanvas.evaluate(node=>[getComputedStyle(node).overflow,node.scrollLeft,node.scrollTop]),["hidden",0,0]);
    if (process.env.FF_WORKSTATION_FX_SHOTS) await page.screenshot({path:path.join(process.env.FF_WORKSTATION_FX_SHOTS,"inspector-image-panned.png")});
    await inspector.getByRole("button",{name:"适应窗口",exact:true}).click();
    const reset=await image.boundingBox();
    for (const key of ["x","y","width","height"]) near(reset[key],fitted[key]);
    await inspector.getByRole("button",{name:"适应窗口",exact:true}).press("Escape");
    await page.waitForFunction(()=>document.activeElement?.getAttribute("aria-label")==="预览 diagram.png");
    assert.equal(await folder.getAttribute("aria-expanded"),"true");

    await page.locator("#open-settings").click();
    await theme.selectOption("system");
    for (const colorScheme of ["light","dark"]) {
      await page.emulateMedia({colorScheme});
      await page.waitForFunction(value=>document.documentElement.dataset.theme===value,colorScheme);
    }
    await theme.selectOption("light");
    await page.keyboard.press("Escape");
    await page.reload();
    await page.locator("#open-settings").click();
    assert.equal(await theme.inputValue(),"light");
    assert.equal(await page.locator("html").getAttribute("data-theme"),"light");
    await page.keyboard.press("Escape");

    assert.deepEqual(errors,[]);
    console.log("PASS six settings, scoped menus, flat federation roster, four preview tabs, image pan/fit without scrollbars, width and file restoration");
  } finally {
    await browser.close();
  }
}
verify().catch(error=>{console.error(error);process.exitCode=1;});
