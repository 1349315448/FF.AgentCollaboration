const assert = require("node:assert/strict");
const {execFileSync} = require("node:child_process");
const { chromium } = require("playwright");

const [base, group, member, linked] = process.argv.slice(2);

async function watchFlight(page,reducedMotion="no-preference"){
  await page.emulateMedia({reducedMotion});
  await page.evaluate(()=>{
    window.flightObserver?.disconnect();
    window.chatFlightFrames=[];
    window.flightObserver=new MutationObserver(records=>{
      for(const record of records) for(const node of record.addedNodes){
        if(!node.matches?.(".chat-envelope-flight"))continue;
        const motion=node.getAnimations()[0],frames=motion.effect.getKeyframes();
        const right=Math.max(...frames.map(frame=>Number(frame.transform.match(/translate\((-?\d+)px/)[1])+9));
        const record=[frames[0].transform,frames.at(-1).transform,right,!!document.querySelector(".chat-flight-trail,.chat-flick-hand"),motion.effect.getTiming().duration];
        const xy=frame=>frame.transform.match(/translate\((-?\d+)px,\s*(-?\d+)px\)/).slice(1,3).map(Number);
        const distance=(first,last)=>{
          const [ax,ay]=xy(frames[first]), [bx,by]=xy(frames[last]);
          return Math.hypot(bx-ax,by-ay);
        };
        record.push([distance(0,4),distance(10,14),distance(20,24)]);
        window.chatFlightFrames.push(record);
        motion.finished.then(()=>{record[1]=motion.effect.getKeyframes().at(-1).transform;});
      }
    });
    window.flightObserver.observe(document.body,{childList:true});
  });
}

function sendAsLeader(args){
  return require("./agent_cli.cjs")(process.env.FF_CHAT_TEST_HOST,base,process.env.FF_P0_WINDOW_GRANT,"send-to-agent",args);
}

function frameAt(frame,box){
  const [,x,y]=frame.match(/translate\((-?\d+)px,\s*(-?\d+)px\)/);
  return Math.abs(Number(x)+9-box.x-box.width/2)<2 && Math.abs(Number(y)+6-box.y-box.height/2)<2;
}

async function checkInvite(context, provider, requesterUrl, requesterGroup) {
  const [fixture,dll,providerDb,requesterDb]=process.argv.slice(7);
  const invoke=(operation,id,body={})=>JSON.parse(execFileSync("dotnet",
    [fixture,dll,providerDb,operation,id,requesterDb],
    {input:JSON.stringify(body),encoding:"utf8",timeout:15000,windowsHide:true}));
  const sync=id=>{if(fixture) invoke("sync",id);};
  let pendingInvite;
  if (fixture) await provider.route(/\/api\/peers\/windows\/[a-f0-9]{32}(?:\/group-share)?$/,async route=>{
    const path=new URL(route.request().url()).pathname.split("/");
    const op=path.at(-1)==="group-share"?"create":route.request().method()==="PUT"?"enable":"get";
    if(op==="create"&&pendingInvite) await pendingInvite;
    await route.fulfill({json:invoke(op,path[4],route.request().postDataJSON()??{})});
  });
  const panel=page=>page.getByRole("dialog",{name:"协作",exact:true});
  const chat=page=>page.getByRole("region",{name:"小组群聊"});
  const card=(page,purpose)=>chat(page).locator(".chat-message").filter({
    has:page.locator(".chat-text").getByText(purpose,{exact:true})});
  const incoming=(page,purpose)=>chat(page).locator(".chat-message").filter({
    hasText:"用途："+purpose}).filter({has:page.locator(".chat-application-card")});
  const button=(page,name)=>panel(page).getByRole("button",{name,exact:true});
  const close=page=>button(page,"关闭协作").click();
  const manage=page=>chat(page).locator(".chat-header").getByRole("button",{name:/^协作(?:\s|$)/}).first().click();
  async function open(page,url,id){
    await page.goto(url,{waitUntil:"domcontentloaded"});
    await chat(page).waitFor();
    const tab=page.locator('.topic-tab[data-topic="'+id+'"]');
    await tab.waitFor();
    if(await tab.getAttribute("aria-current")!=="page") await tab.click();
    await page.waitForFunction(id=>document.querySelector('.topic-tab[data-topic="'+id+'"][aria-current=page]')!=null,id);
  }
  await provider.addInitScript(()=>{
    Object.defineProperty(navigator,"clipboard",{value:{writeText:async value=>{window.copiedGroupInvite=value;}}});
  });
  await open(provider,base,group);
  const requester=await context.newPage();
  await open(requester,requesterUrl,requesterGroup);

  const providerState=await (await provider.request.get(base+"/api/state")).json();
  const leader=providerState.topics.find(t=>t.id===group).leaderWindowId;
  const shareState=async()=>fixture?invoke("get",leader):await (await provider.request.get(base+"/api/peers/windows/"+leader)).json();
  assert.equal((await shareState()).enabled,false);

  async function share(purpose, selected=false){
    await manage(provider);
    await button(provider,"＋ 分享协作").click();
    assert(await button(provider,"＋ 加入协作").isVisible());
    await panel(provider).getByLabel("合作用途").fill(purpose);
    const scope=panel(provider).getByLabel("分享成员范围");
    assert.equal(await scope.inputValue(),"all");
    await panel(provider).getByLabel("连接方式").selectOption("direct");
    if(selected){
      await button(provider,"生成协作链接").click();
      await button(provider,"复制链接").waitFor();
      await scope.selectOption("selected");
      assert.equal(await button(provider,"复制链接").count(),0);
      assert.equal(await panel(provider).getByLabel("生成的协作链接").count(),0);
      await scope.selectOption("all");
      assert.equal(await button(provider,"复制链接").count(),0,"restoring the original scope must still require a new link");
      await scope.selectOption("selected");
      await panel(provider).getByLabel("@甲组组员",{exact:true}).check();
      await panel(provider).getByLabel("@甲组未选",{exact:true}).check();
      await button(provider,"生成协作链接").click();
      await button(provider,"复制链接").waitFor();
      await panel(provider).getByText("权限与配额",{exact:true}).click();
      const quota=panel(provider).getByLabel("次数配额");
      await quota.selectOption("total");
      assert.equal(await button(provider,"复制链接").count(),0);
      await quota.selectOption("daily");
      assert.equal(await button(provider,"复制链接").count(),0,"restoring the original quota must still require a new link");
      if(fixture){
        let releaseInvite;
        pendingInvite=new Promise(resolve=>{releaseInvite=resolve;});
        const generate=button(provider,"生成协作链接");
        const [request]=await Promise.all([
          provider.waitForRequest(req=>req.method()==="POST"&&req.url().endsWith("/group-share")),generate.click(),
        ]);
        try {
          const purposeField=panel(provider).getByLabel("合作用途");
          await purposeField.fill(purpose+"（修改中）");
          await purposeField.fill(purpose);
        } finally {
          pendingInvite=undefined;
          releaseInvite();
        }
        assert((await request.response()).ok());
        await panel(provider).locator('button[type="submit"]:enabled').waitFor();
        assert.equal(await button(provider,"复制链接").count(),0,"a response to a superseded draft must not show a link");
      }
    }
    await button(provider,"生成协作链接").click();
    await button(provider,"复制链接").click();
    await panel(provider).getByText("协作链接已复制。",{exact:true}).waitFor();
    const link=await provider.evaluate(()=>window.copiedGroupInvite);
    assert.equal(new URL(link).searchParams.get("ffGroup"),"甲组");
    assert.equal((await shareState()).enabled,true);
    await close(provider);
    return link;
  }
  async function join(link,purpose){
    await manage(requester);
    await button(requester,"＋ 加入协作").click();
    await panel(requester).getByLabel("协作链接",{exact:true}).fill(link);
    await panel(requester).getByText(/对方 · 甲组.*直连/).waitFor();
    assert.equal(await panel(requester).getByLabel("合作用途").inputValue(),purpose);
    const [created]=await Promise.all([
      requester.waitForResponse(r=>r.url()===requesterUrl+"/api/peers/groups"&&r.request().method()==="POST"),
      button(requester,"提交协作申请").click(),
    ]);
    assert(created.ok(),await created.text());
    const {id}=await created.json();
    await panel(requester).waitFor({state:"hidden"});
    await card(requester,purpose).getByText("等待对方审核",{exact:true}).waitFor();
    sync(id);
    await incoming(provider,purpose).getByRole("button",{name:"同意",exact:true}).waitFor();
    await chat(provider).locator(".chat-header").getByText("1 待审",{exact:true}).waitFor();
    return id;
  }
  async function decide(page,groupId,click) {
    const [change]=await Promise.all([
      page.waitForResponse(r=>r.url().endsWith("/api/peers/groups/"+groupId)&&r.request().method()==="PUT"),click()
    ]);
    assert(change.ok(),await change.text());
    sync(groupId);
  }
  const rejected="双方实时拒绝";
  const rejectedId=await join(await share(rejected),rejected);
  await decide(provider,rejectedId,()=>incoming(provider,rejected).getByRole("button",{name:"拒绝",exact:true}).click());
  await incoming(provider,rejected).getByText("已拒绝",{exact:true}).waitFor();
  await card(requester,rejected).getByText("对方已拒绝",{exact:true}).waitFor();

  const withdrawn="双方实时撤回";
  const withdrawnId=await join(await share(withdrawn),withdrawn);
  await card(requester,withdrawn).getByRole("button",{name:"撤回申请",exact:true}).click();
  await decide(requester,withdrawnId,()=>requester.getByRole("dialog",{name:"撤回申请",exact:true}).getByRole("button",{name:"撤回",exact:true}).click());
  await card(requester,withdrawn).getByText("已解除协作",{exact:true}).waitFor();
  await incoming(provider,withdrawn).getByText("已解除",{exact:true}).waitFor();

  const selected="指定两位成员";
  const selectedLink=await share(selected,true);
  const changed=new URL(selectedLink);
  changed.searchParams.set("ffMember",leader);
  const selectedId=await join(changed.href,selected);
  await incoming(provider,selected).getByRole("button",{name:"同意",exact:true}).click();
  const field=panel(provider).getByLabel("本组参与成员范围");
  assert.equal(await field.inputValue(),"selected");
  assert.equal(await field.locator('option[value="all"]').count(),0);
  assert.equal(await panel(provider).getByLabel(/@甲组组长/).count(),0);
  assert(await panel(provider).getByLabel("@甲组组员",{exact:true}).isChecked());
  assert(await panel(provider).getByLabel("@甲组未选",{exact:true}).isChecked());
  const overbroad=await provider.request.put(base+"/api/peers/groups/"+selectedId,{data:{
    memberMode:"all",members:[],policy:{action:"approve",permissionMode:"read_only",quotaMode:"daily",quotaLimit:20}
  }});
  assert.equal(overbroad.status(),403,await overbroad.text());
  await decide(provider,selectedId,()=>button(provider,"同意协作").click());
  await panel(provider).locator(".group-collab-summary").getByText(/^已同意/).waitFor();
  await close(provider);
  await card(requester,selected).getByRole("status").getByText(/对方已同意/).waitFor();
  await card(requester,selected).getByRole("button",{name:"查看协作",exact:true}).click();
  await button(requester,"解除协作").click();
  await decide(requester,selectedId,()=>requester.getByRole("dialog",{name:"解除协作",exact:true}).getByRole("button",{name:"解除",exact:true}).click());
  await close(requester);
  await card(requester,selected).getByText("已解除协作",{exact:true}).waitFor();
  await incoming(provider,selected).getByText("已解除",{exact:true}).waitFor();

  for (const viewport of [{width:390,height:844},{width:375,height:667},{width:1280,height:800}]) {
    await requester.setViewportSize(viewport);
    await manage(requester);
    await button(requester,"＋ 加入协作").click();
    const size=await panel(requester).evaluate(node=>({
      width:node.getBoundingClientRect().width,scrollWidth:node.scrollWidth,viewport:innerWidth,
    }));
    assert(size.scrollWidth<=size.width+1 && size.width<=size.viewport,JSON.stringify(size));
    await close(requester);
  }
  await requester.setViewportSize({width:1460,height:900});
  const approved="常驻接口审阅";
  const approvedId=await join(await share(approved),approved);
  await decide(provider,approvedId,()=>incoming(provider,approved).getByRole("button",{name:"同意",exact:true}).click());
  await incoming(provider,approved).getByText("已同意",{exact:true}).waitFor();
  await card(requester,approved).getByRole("status").getByText(/对方已同意/).waitFor();
  await requester.reload();
  await card(requester,approved).getByRole("status").getByText(/对方已同意/).waitFor();
  assert.equal(await card(requester,approved).count(),1);
  const memberId=providerState.windows.find(({agent})=>agent.topicId===group&&agent.name==="甲组组员").agent.id;
  const desk=provider.locator('[data-workstation="'+memberId+'"]');
  await desk.hover();
  await desk.getByRole("button",{name:"更多工位操作",exact:true}).click();
  await desk.getByRole("button",{name:"分享协作",exact:true}).click();
  assert.equal(await panel(provider).getByLabel("分享成员范围").inputValue(),"selected");
  assert(await panel(provider).getByLabel("@甲组组员",{exact:true}).isChecked());
  assert(!await panel(provider).getByLabel("@甲组未选",{exact:true}).isChecked());
  await close(provider);
  const purpose="旧链接单 Agent 申请";
  const response=await requester.request.post(requesterUrl+"/api/peers/remotes",{data:{
    link:(await shareState()).link,topicId:requesterGroup,purpose,
  }});
  assert(response.ok(),await response.text());
  const remote=(await response.json()).id;
  if (fixture) invoke("sync-agent",remote);
  const legacyCard=chat(requester).locator(".chat-message").filter({hasText:purpose});
  await legacyCard.getByText("等待对方审核",{exact:true}).waitFor();
  const grant=await provider.waitForFunction(async purpose=>{
    const state=await (await fetch("/api/peers")).json();
    return state.grants?.find(item=>item.purpose===purpose)?.id;
  },purpose);
  const approval=await provider.request.put(base+"/api/peers/grants/"+await grant.jsonValue(),{data:{action:"approve"}});
  assert(approval.ok(),await approval.text());
  if (fixture) invoke("sync-agent",remote);
  await legacyCard.getByText("对方已同意",{exact:true}).waitFor();
  console.log("PASS two workbenches in Chromium ("+(fixture?"controlled transport":"native TLS")+"): scoped share, auto-enable, two-way cards, approval, rejection, withdrawal, revoke, legacy single-Agent link and three viewports");
}

async function checkLayout(page, ids) {
  await page.setViewportSize({width:2048,height:1000});
  await page.emulateMedia({reducedMotion:"reduce"});
  await page.route(url=>url.pathname==="/api/state",async route=>{
    const response=await route.fetch();
    const data=await response.json();
    for(const view of data.windows.filter(view=>ids.includes(view.agent.id))){
      view.agent.online=true;
      view.terminal=view.agent.id;
    }
    await route.fulfill({response,json:data});
  });
  await page.routeWebSocket(/\/api\/windows\/[^/]+\/terminal/,socket=>{
    socket.send(JSON.stringify({cols:80,rows:24,replayThrough:0}));
  });
  await page.goto(base);
  await page.locator('.topic-choice[data-topic="'+group+'"] .topic-label').press("Enter");
  await page.waitForFunction(id=>selectedTopicId===id,group);
  await page.locator("#toggle-inspector").click();
  assert(await page.locator("#inspector-shell").isHidden());
  const agent = id => page.locator('.tree-agent[data-agent="'+id+'"] .member-name');
  const tile = id => page.locator('.pane[data-window="'+id+'"] .terminal-title');
  const visible = () => page.locator(":is(#primary-panes,#panes) > .pane:visible");
  const order = [ids[2],ids[0],ids[1],...ids.slice(3)];
  const openTile = async id => {
    await agent(id).press("Enter");
    await page.waitForFunction(id=>layout.openedIds.includes(id),id);
  };
  await page.setViewportSize({width:1130,height:900});
  await openTile(order[0]);
  await openTile(order[1]);
  const boxes = count => Promise.all(order.slice(0,count).map(id=>tile(id).evaluate(title=>{
    // 测量网格分配的位置，忽略窗格移动动画的临时位移。
    const pane=title.closest(".pane");
    return {x:pane.offsetLeft,y:pane.offsetTop};
  })));
  const [upper,lower] = await boxes(2);
  assert.equal(upper.x,lower.x);
  assert(lower.y>upper.y);
  await openTile(order[2]);
  const [first,second,third] = await boxes(3);
  assert.equal(first.y,second.y);
  assert(second.x>first.x);
  assert(third.y>first.y);
  await page.setViewportSize({width:2048,height:1000});
  for (const id of order.slice(3,9)) await openTile(id);
  await page.waitForFunction(list=>list.every(id=>panes.get(id)?.socket?.readyState===WebSocket.OPEN),ids);
  await page.evaluate(list=>{window.testTerminals=list.map(id=>[id,panes.get(id).term,panes.get(id).socket]);},ids);
  const positions=()=>visible().evaluateAll(nodes=>nodes.map(node=>{
    const rect=node.getBoundingClientRect();
    return [node.dataset.window,rect.x,rect.y,rect.bottom];
  }).sort(([a],[b])=>a.localeCompare(b)));
  const rectangles=await positions();
  assert.equal(rectangles.length,9);
  assert.equal(new Set(rectangles.map(rect=>rect[1])).size,3);
  assert.equal(new Set(rectangles.map(rect=>rect[2])).size,3);
  const workspace = await page.locator("#workspace-layout").boundingBox();
  assert(rectangles.every(rect=>rect[3]<=workspace.y+workspace.height));
  assert.equal(await page.locator(".collaboration-scroll").evaluate(node=>getComputedStyle(node).overflowY),"clip");

  await tile(ids[4]).dblclick();
  assert.equal(await visible().count(),1);
  await tile(ids[4]).dblclick();
  assert.equal(await visible().count(),9);
  assert.deepEqual(await positions(),rectangles);

  for(const accept of [false,true]){
    await agent(ids[9]).press("Enter");
    const dialog=page.locator("#confirm-action");
    await dialog.waitFor();
    const prompt=await dialog.locator(".ui-dialog-body").textContent();
    assert.match(prompt,/达到 9 个.*\n收起最早打开的 @窗格 03/);
    await dialog.locator(accept?'[value="confirm"]':'[value="cancel"]').click();
    await tile(accept?ids[9]:ids[2]).waitFor();
    assert.equal(await visible().count(),9);
    assert.equal(await tile(ids[2]).isVisible(),!accept);
    assert.equal(await tile(ids[9]).isVisible(),accept);
  }
  assert(await page.evaluate(()=>window.testTerminals.every(([id,term,socket])=>
    panes.get(id).term===term&&panes.get(id).socket===socket&&socket.readyState===WebSocket.OPEN)));

  await page.setViewportSize({width:1070,height:630});
  await page.waitForFunction(()=>document.querySelectorAll('#panes > .pane').length<9);
  const temporarilyHidden=await page.evaluate(list=>list.find(id=>layout.openedIds.includes(id)&&panes.get(id).surface.hidden),ids);
  assert(temporarilyHidden);
  await agent(temporarilyHidden).press("Enter");
  assert(await tile(temporarilyHidden).isVisible());
  await page.setViewportSize({width:2048,height:1000});
  await page.waitForFunction(()=>document.querySelectorAll('#panes > .pane').length===9);
  console.log("PASS adaptive terminal grid, focus and restore, FIFO confirmation, persistent terminal sockets");
}

async function run() {
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH || undefined });
  try {
    const context = await browser.newContext({ viewport: { width: 1460, height: 900 } });
    const page = await context.newPage();
    if (member==="--revoke") {
      const [method, path]=process.argv.slice(6);
      await page.goto(base);
      const row=page.locator('.topic-choice[data-topic="'+group+'"]');
      await row.locator(".topic-label").press("Enter");
      const expand=row.getByRole("button",{name:/展开.*的 Agent/});
      if (await expand.count()) await expand.click();
      const revoke=page.locator('[data-nav-topic="'+group+'"]').locator(linked);
      const dialog=page.getByRole("dialog",{name:"解除协作"});
      const outcome=page.locator(".ui-toast");
      async function openConfirmation() {
        await revoke.locator("..").hover();
        await revoke.click();
        await dialog.waitFor();
      }
      await openConfirmation();
      assert.equal(await page.evaluate(()=>document.activeElement.value),"cancel");
      if (process.env.FF_REVOKE_SCREENSHOT && path.includes("/contacts/"))
        await page.screenshot({path:process.env.FF_REVOKE_SCREENSHOT});
      await page.keyboard.press("Escape");
      await dialog.waitFor({state:"hidden"});
      assert(await revoke.isVisible());
      await page.route(url=>url.pathname+url.search===path,route=>route.fulfill({status:409,json:{error:"协作状态已变更，请重试。"}}),{times:1});
      await openConfirmation();
      await dialog.getByRole("button",{name:"解除",exact:true}).click();
      await page.locator('.ui-toast[data-kind="error"]').getByText("协作状态已变更，请重试。").waitFor();
      assert(await revoke.isVisible());
      await openConfirmation();
      const [result]=await Promise.all([
        page.waitForResponse(r=>r.request().method()===method && r.url()===base+path),
        dialog.getByRole("button",{name:"解除",exact:true}).click()
      ]);
      assert(result.ok(),await result.text());
      await revoke.waitFor({state:"detached"});
      await outcome.getByText(/已解除与/).waitFor({timeout:12000});
      console.log("PASS revoke confirmation, Escape, error recovery, scoped request, row refresh and queued success toast: "+path);
      return;
    }
    const errors = [];
    page.on("pageerror", error => errors.push(error.message));
    if (member==="--layout") {
      await checkLayout(page,process.argv.slice(5));
      assert.deepEqual(errors,[]);
      return;
    }
    if (member==="--invite") {
      await checkInvite(context,page,linked,process.argv[6]);
      assert.deepEqual(errors,[]);
      return;
    }
    await page.goto(base);
    const chat = page.getByRole("region", { name: "小组群聊" });
    const menu = name => page.locator(".workbench-menu summary").filter({hasText:new RegExp("^"+name+"$")});
    const input = chat.getByRole("textbox", { name: "群聊消息" });
    await page.locator(".brand").getByLabel(/^软件版本 Base v\d+\.\d+\.\d+/).waitFor();
    const markBox=await page.locator("#project-collapse").boundingBox();
    const dotBox=await page.locator(".platform-mark #connection").boundingBox();
    assert(dotBox.x>=markBox.x+markBox.width/2 && dotBox.y>=markBox.y+markBox.height/2);
    assert(dotBox.x+dotBox.width<=markBox.x+markBox.width && dotBox.y+dotBox.height<=markBox.y+markBox.height);
    if (member==="--external-user") {
      const project=page.locator(".project-select").first();
      if (await project.getAttribute("aria-expanded")==="false") await project.click();
      await page.locator('.topic-choice[data-topic="'+group+'"] .topic-label').click();
      const branch=page.locator('.topic-choice[data-topic="'+group+'"]').getByRole("button",{name:/展开|收起/});
      if(await branch.getAttribute("aria-expanded")==="false")await branch.click();
      const topicTree=page.locator('[data-nav-topic="'+group+'"]');
      const ownMembers=topicTree.locator('[data-collab-branch="own"]');
      const contact=ownMembers.locator(".tree-remote").filter({hasText:"@提供组组长"});
      await contact.locator(".remote-origin").waitFor();
      assert.equal(await topicTree.getByText("外部 Agent",{exact:true}).count(),0);
      assert(await contact.locator(":scope > svg").isVisible());
      assert.equal((await contact.boundingBox()).height,28);
      assert.match(await contact.locator(".remote-identity").textContent(),/^@提供组组长\[.+\]$/);
      for (const control of [":scope > svg",":scope > .nav-dot",".remote-origin",".remote-engine"]) {
        const row=await contact.boundingBox(), part=await contact.locator(control).boundingBox();
        assert(part.x>=row.x && part.x+part.width<=row.x+row.width);
        assert(Math.abs(part.y+part.height/2-row.y-row.height/2)<3);
      }
      const summary=ownMembers.locator(":scope > summary");
      await summary.click();
      assert(!(await contact.isVisible()));
      const textX=await summary.evaluate(node=>{
        const range=document.createRange();
        range.selectNodeContents(node);
        return range.getBoundingClientRect().left;
      });
      assert(textX>(await topicTree.locator(".topic-label").boundingBox()).x+8);
      await summary.click();
      await contact.waitFor();
      await input.fill("@提供");
      await chat.getByRole("option",{name:/@提供组组长/}).click();
      await chat.getByRole("group",{name:"发送目标"}).getByText("@提供组组长",{exact:true}).waitFor();
      await page.keyboard.insertText("请核对接口");
      await input.press("Enter");
      await chat.locator(".chat-message").filter({hasText:"@提供组组长 请核对接口"}).locator(".chat-receipts").waitFor();
      await page.route(url=>url.pathname==="/api/state",async route=>{
        const response=await route.fetch(), data=await response.json();
        for(const peer of data.federation.remotes) {peer.connected=false;peer.deniedAgentIds=[];}
        await route.fulfill({response,json:data});
      });
      await page.evaluate(()=>refresh());
      await contact.getByText("断联",{exact:true}).waitFor();
      assert.match(await contact.getAttribute("title"),/断联/);
      assert.deepEqual(errors,[]);
      return;
    }
    if (process.argv.includes("--permanent")) {
      const topic=page.locator('.topic-choice[data-topic="'+group+'"]');
      await topic.locator(".topic-label").click();
      await chat.getByRole("button",{name:process.argv.includes("--lender")?"甲组":"乙组",exact:true}).waitFor();
      const toggle=topic.getByRole("button",{name:/展开|收起/});
      if(await toggle.getAttribute("aria-expanded")==="false")await toggle.click();
      const peer=page.locator('.tree-group-person[data-remote-id="'+linked+'"]');
      const railTopic=page.locator('[data-nav-topic="'+group+'"]');
      if(process.argv.includes("--lender")){
        const badge=railTopic.getByRole("button",{name:"@甲组组员 协作中 1"});
        assert.equal(await badge.getAttribute("aria-expanded"),"false");
        const partners=railTopic.locator('[data-collab-branch="partners"]');
        assert.equal(await partners.count(),1);
        assert.equal(await partners.locator(".tree-loan-group,.tree-group-person").count(),0);
        await badge.click();
        await peer.waitFor();
        assert.equal(await peer.locator("xpath=ancestor::li[@data-cooperation-owner]").getAttribute("data-cooperation-owner"),member);
        await badge.click();
        await page.getByRole("button",{name:"多窗口",exact:true}).click();
        await watchFlight(page);
        const endpoint=await badge.boundingBox();
        await page.evaluate(({topic,target,source})=>window.dispatchEvent(new CustomEvent("ff:chat-flight",{detail:{
          topic,source,receipts:[{target}]
        }})),{topic:group,source:member,target:linked});
        await page.waitForFunction(()=>window.chatFlightFrames.length>0);
        const [frame]=await page.evaluate(()=>window.chatFlightFrames);
        assert(frameAt(frame[1],endpoint),"folded loan receives its envelope on the owner's badge");
        return;
      }
      await peer.waitFor();
      assert.equal((await peer.boundingBox()).height,28);
      assert((await peer.locator("xpath=ancestor::details[1]/summary").textContent()).startsWith("甲组 · "));
      assert.equal(await railTopic.locator(".tree-group-person").filter({hasText:"@甲组组长"}).count(),0);
      await peer.dblclick();
      const panel=page.getByRole("dialog",{name:"小组合作"});
      await panel.getByText("乙组 ↔ 甲组",{exact:true}).waitFor();
      await panel.getByRole("button",{name:"关闭小组合作"}).click();
      await input.fill("@甲组组员");
      await chat.getByRole("option",{name:/@甲组组员/}).waitFor();
      await input.fill("#");
      await chat.getByRole("option",{name:/^#.* · 用户.*甲组/}).click();
      const reference=(await input.inputValue()).trimEnd();
      assert.match(reference,/^#.+ · 用户$/);
      await input.press("Enter");
      const quotedUser=chat.locator(".chat-message").filter({hasText:reference});
      await quotedUser.locator(".chat-reference").waitFor();
      assert.equal(await quotedUser.locator(".chat-receipts").count(),0);
      assert.deepEqual(errors,[]);
      console.log("PASS Chromium permanent group tree, fixed row height, @ selector and Base marker");
      return;
    }
    const post = text => chat.locator(".chat-message").filter({hasText:text});
    const repo = page.locator(".project-select").filter({has:page.locator('strong[data-path$="repo"]')});
    await repo.waitFor();
    if (await repo.getAttribute("aria-expanded")==="false") await repo.click();
    await page.locator('.topic-choice[data-topic="'+group+'"] .topic-label').click();
    await input.waitFor();
    await chat.locator(".current-topic-title").filter({hasText:/^开发$/}).waitFor();
    await post("普通记录，无 Agent 调用").waitFor();
    const fileToggle=page.getByRole("button",{name:"切换右侧文件栏",exact:true});
    assert(await fileToggle.isVisible() && await page.locator("#inspector-shell").isVisible());
    await fileToggle.click();
    const expanded=(await post("普通记录，无 Agent 调用").boundingBox()).width;
    assert(expanded>800);
    await page.keyboard.press("Control+Alt+b");
    assert(await page.locator("#inspector-shell").isVisible());
    assert((await post("普通记录，无 Agent 调用").boundingBox()).width<expanded);
    const note = "浏览器发群记录";
    await input.fill(note);
    await input.press("Shift+Enter");
    await page.keyboard.insertText("第二行");
    assert.equal(await input.inputValue(),note+"\n第二行");
    assert.equal(await post(note).count(),0);
    await input.press("Enter");
    await post(note).waitFor();
    assert.equal(await post(note).locator(".chat-text").textContent(),note+"\n第二行");
    assert.equal(await post(note).locator(".chat-receipts").count(),0);
    assert.equal(await post(note).locator(".chat-destination").getAttribute("title"),"发给 群聊");
    const route=async(text,from,to)=>{
      const head=post(text).locator(".chat-message-body > header");
      assert.equal(await head.locator("strong").innerText(),from);
      assert.equal((await head.locator(".chat-destination").innerText()).trim(),"→ "+to);
    };
    await route("组长多选","@组长","@开发、@测试组长");
    await route("开发完成","@开发","我");

    // 该用例由数据库构造成员，工作台不会为这些成员起真实 CLI 进程。在视图边界给一位成员设置在线状态。
    const stateApi=url=>url.pathname==="/api/state";
    const onlineFixture=async route=>{
      const response=await route.fetch();
      const data=await response.json();
      const windowView=data.windows.find(view=>view.agent.id===member);
      if(windowView){windowView.agent.online=true;windowView.activity="working";}
      await route.fulfill({response,json:data});
    };
    await page.route(stateApi,onlineFixture);
    await page.evaluate(async()=>{await refresh();await refresh();});
    await input.fill("@");
    await chat.getByRole("option", {name:/@离线成员/}).waitFor();
    const options=await chat.getByRole("option").allTextContents();
    const onlineIndex=options.findIndex(item=>item.includes("@开发"));
    assert(onlineIndex>=0 && onlineIndex<options.findIndex(item=>item.includes("@离线成员")),options.join(" / "));
    const pickerStyle=await page.addStyleTag({content:"#chat-recipients {max-height:56px}"});
    await page.mouse.move(0,0);
    for(const marker of ["@","#"]) {
      await input.fill(marker);
      const list=chat.getByRole("listbox");
      const choices=list.getByRole("option");
      await choices.last().waitFor();
      const activeVisible=()=>list.evaluate(node=>{
        const option=node.querySelector('[aria-selected="true"]');
        const top=node.getBoundingClientRect().top+node.clientTop;
        const row=option.getBoundingClientRect();
        return row.top>=top-1 && row.bottom<=top+node.clientHeight+1;
      });
      await input.press("ArrowUp");
      assert.equal(await choices.last().getAttribute("aria-selected"),"true");
      assert(await activeVisible(),marker+" last option stays visible when wrapping up");
      await input.press("ArrowDown");
      assert.equal(await choices.first().getAttribute("aria-selected"),"true");
      assert(await activeVisible(),marker+" first option stays visible when wrapping down");
      await input.press("ArrowDown");
      assert(await activeVisible(),marker+" next option stays visible when navigating down");
      assert(await input.evaluate(field=>document.activeElement===field));
    }
    await pickerStyle.evaluate(style=>style.remove());
    await input.fill("@");
    const animation=lamp=>lamp.evaluate(node=>[getComputedStyle(node).animationName,getComputedStyle(node).animationDuration]);
    assert.deepEqual(await animation(chat.getByRole("option", {name:/@开发/}).locator(".nav-dot")),["agent-breathe","0.65s"]);
    assert.deepEqual(await animation(post("开发完成").locator(".chat-sender-status .nav-dot")),["agent-breathe","0.65s"]);
    await page.unroute(stateApi,onlineFixture);
    await input.fill("请看看接口");
    await input.evaluate(field=>field.setSelectionRange(1,1));
    await page.keyboard.insertText("@开");
    await chat.getByRole("option", {name:/@开发/}).waitFor();
    await input.press("Enter");
    assert.equal(await input.inputValue(),"请@开发 看看接口");
    assert.equal(await chat.getByRole("checkbox",{name:"需要回报结果"}).count(),0);
    await input.press("End");
    const ime=await context.newCDPSession(page);
    await ime.send("Input.imeSetComposition",{text:"ceshi",selectionStart:5,selectionEnd:5});
    assert(await input.evaluate(node=>node.dispatchEvent(new KeyboardEvent("keydown",{
      key:"Enter",isComposing:true,bubbles:true,cancelable:true
    }))));
    await ime.send("Input.imeSetComposition",{text:"测试",selectionStart:2,selectionEnd:2});
    await ime.send("Input.insertText",{text:"测试"});
    await ime.detach();
    await page.keyboard.insertText(" 请找 #离");
    await chat.getByRole("option",{name:/#离线成员/}).waitFor();
    await input.press("Enter");
    await page.keyboard.insertText("核对");
    assert.equal(await chat.locator(".chat-editor .chat-address").textContent(),"@开发");
    assert.equal(await chat.locator(".chat-editor .chat-reference").textContent(),"#离线成员");
    await chat.getByRole("button",{name:"发送",exact:true}).waitFor();
    const localBranch=page.locator('.topic-choice[data-topic="'+group+'"]').getByRole("button",{name:/展开|收起/});
    if(await localBranch.getAttribute("aria-expanded")==="false") await localBranch.click();
    const memberRowInGroup=page.locator('[data-nav-topic="'+group+'"] .tree-agent[data-agent="'+member+'"]');
    const leadRow=page.locator('[data-nav-topic="'+group+'"] .tree-agent').filter({hasText:"@组长"});
    await page.getByRole("button",{name:"多窗口",exact:true}).click();
    await watchFlight(page);
    await input.press("Enter");
    const inline="请@开发 看看接口测试 请找 #离线成员 核对";
    await post(inline).locator(".chat-receipts").waitFor();
    await route(inline,"我","@开发");
    assert.equal(await post(inline).locator(".chat-text").textContent(),inline);
    assert.equal(await post(inline).locator(".chat-text .chat-address").textContent(),"@开发");
    assert.equal(await post(inline).locator(".chat-text .chat-reference").textContent(),"#离线成员");
    const response = await page.request.get(base+"/api/topics/"+group+"/chat");
    const addressed = (await response.json()).find(item=>item.text===inline);
    assert.deepEqual(addressed.receipts.map(receipt=>receipt.target),[member]);
    await page.waitForFunction(()=>window.chatFlightFrames.length===1);
    await page.waitForFunction(()=>!document.querySelector(".chat-envelope-flight"));
    const [outbound]=await page.evaluate(()=>window.chatFlightFrames);
    const composerBox=await input.boundingBox(),memberBox=await memberRowInGroup.boundingBox();
    assert(frameAt(outbound[0],composerBox)&&frameAt(outbound[1],memberBox),
      "composer to chosen member: "+JSON.stringify({outbound,composerBox,memberBox}));
    assert.equal(outbound[3],false,"only the envelope is painted");
    assert(outbound[4]>=1050 && outbound[4]<=1850,"flight uses the former arc-length timing");
    const roll=Number(outbound[1].match(/rotate\((-?\d+)deg\)/)[1]);
    assert(Math.abs(roll)>=360 && Math.abs(roll)<=1800 && roll%360===0,"envelope lands level");
    await watchFlight(page);
    sendAsLeader({target:member,message:"成员间弧线测试"});
    await post("成员间弧线测试").waitFor();
    await page.waitForFunction(()=>window.chatFlightFrames.length===1);
    const [between]=await page.evaluate(()=>window.chatFlightFrames);
    assert(frameAt(between[0],await leadRow.boundingBox())&&frameAt(between[1],await memberRowInGroup.boundingBox()),"member to member");
    const rail=await page.locator("#project-tabs").boundingBox();
    assert(between[2]>rail.x+rail.width,"path leaves the tree before returning");
    const [outSpeed,turnSpeed,returnSpeed]=between[5];
    assert(outSpeed>2*turnSpeed && returnSpeed>2*turnSpeed,"launch and return are faster than the turn");
    await page.waitForFunction(()=>!document.querySelector(".chat-envelope-flight"));
    await watchFlight(page);
    sendAsLeader({target:"@工作台用户",message:"新交付回复飞行测试",files:["接口说明.md"]});
    const replyHead=post("新交付回复飞行测试").locator(".chat-message-body > header");
    await replyHead.waitFor();
    await page.waitForFunction(()=>window.chatFlightFrames.length===1);
    const [inbound]=await page.evaluate(()=>window.chatFlightFrames);
    const edge=await chat.boundingBox();
    const end=inbound[1].match(/translate\((-?\d+)px,\s*(-?\d+)px\)/);
    assert(frameAt(inbound[0],await leadRow.boundingBox())&&Math.abs(Number(end[1])+9-edge.x)<2&&
      Number(end[2])+6>=edge.y&&Number(end[2])+6<=edge.y+edge.height,"reply lands on the near border of the chat");
    await page.waitForFunction(()=>!document.querySelector(".chat-flight-trail,.chat-envelope-flight,.chat-flick-hand"));
    await watchFlight(page,"reduce");
    await page.evaluate(id=>window.dispatchEvent(new CustomEvent("ff:chat-flight",{detail:{
      topic:selectedTopicId,source:"workbench-user",receipts:[{target:id}]
    }})),member);
    await memberRowInGroup.evaluate(row=>Promise.all(row.getAnimations().map(motion=>motion.finished)));
    assert.equal(await page.evaluate(()=>window.chatFlightFrames.length),0,"reduce motion only flashes the recipient");
    await watchFlight(page);

    await input.fill("请记下 #离");
    await chat.getByRole("option",{name:/#离线成员/}).click();
    await input.press("Enter");
    await post("请记下 #离线成员").waitFor();
    assert.equal(await post("请记下 #离线成员").locator(".chat-receipts").count(),0);
    assert.equal(await page.evaluate(()=>window.chatFlightFrames.length),0,"reference-only post has no flight");

    await input.fill("请@开");
    await chat.getByRole("option", {name:/@开发/}).click();
    await input.evaluate(field=>field.setSelectionRange(0,0));
    await page.keyboard.insertText("仅引用 @开发 ");
    await chat.getByRole("button", {name:"发送",exact:true}).waitFor();
    await input.evaluate(field=>{
      const selected=field.value.lastIndexOf("@开发");
      field.setSelectionRange(selected,selected+"@开发".length);
    });
    await input.press("Backspace");
    await page.keyboard.insertText("已删除点名");
    await chat.getByRole("button", {name:"发送",exact:true}).click();
    await post("仅引用 @开发 请已删除点名").waitFor();
    assert.equal(await post("仅引用 @开发 请已删除点名").locator(".chat-receipts").count(),0);

    await input.fill("截图测试");
    const photo = Buffer.from("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+X8YUAAAAASUVORK5CYII=","base64");
    await input.evaluate((field,bytes)=>{
      const transfer = new DataTransfer();
      transfer.items.add(new File([Uint8Array.from(bytes)],"截图.png",{type:"image/png"}));
      field.dispatchEvent(new ClipboardEvent("paste",{bubbles:true,cancelable:true,clipboardData:transfer}));
    },[...photo]);
    await chat.getByRole("button", {name:/截图.png/}).waitFor();
    await chat.getByRole("button", {name:"发送",exact:true}).click();
    await post("截图测试").getByRole("button", {name:"预览 截图.png",exact:true}).click();
    const inspector=page.locator("#inspector-shell");
    await inspector.getByRole("img",{name:"截图.png",exact:true}).waitFor();
    const delivery=post("成果清单");
    assert.equal(await delivery.locator(".chat-destination").getAttribute("title"),"发给 我");
    await delivery.getByRole("button",{name:"接口说明.md",exact:true}).click();
    await inspector.locator(".markdown-preview").getByText("approved project attachment").waitFor();
    await page.setViewportSize({width:2400,height:900});
    const divider=inspector.getByRole("separator",{name:"文件列表宽度"});
    const bounds=await divider.boundingBox();
    assert(bounds,"wide inspector exposes file tree divider");
    await page.mouse.move(bounds.x+3,bounds.y+10);
    await page.mouse.down();
    await page.mouse.move(bounds.x+65,bounds.y+10,{steps:4});
    await page.mouse.up();
    const dragged=Number(await divider.getAttribute("aria-valuenow"));
    assert(dragged>248 && await page.evaluate(()=>Number(localStorage.getItem("ff-file-tree-width")))===dragged);
    await divider.press("ArrowLeft");
    assert.equal(Number(await divider.getAttribute("aria-valuenow")),dragged-16);
    await page.setViewportSize({width:1460,height:900});
    await delivery.getByRole("button",{name:"发布.zip",exact:true}).click();
    await inspector.locator('.file-tree [aria-current="page"][title="src/成果 文件/发布.zip"]').waitFor();
    assert.equal(await inspector.getByRole("tab",{name:"发布.zip",exact:true}).count(),0);
    const url="https://example.org/releases/v1?q=1#download";
    await context.route("https://example.org/**",route=>route.fulfill({body:"fixture"}));
    const [opened]=await Promise.all([context.waitForEvent("page"),delivery.getByRole("link",{name:url,exact:true}).click()]);
    await opened.waitForURL(url);
    assert.equal(await opened.evaluate(()=>window.opener),null);
    await opened.close();
    await page.locator('[data-nav-topic="'+group+'"]').getByRole("button",{name:"＋协作小组"}).click();
    await page.getByRole("button",{name:"本机小组",exact:true}).click();
    const collaboration=page.getByRole("dialog",{name:"小组合作"});
    await collaboration.getByRole("checkbox",{name:"关联 测试",exact:true}).check();
    const peerMembers=collaboration.getByLabel("测试 · 参与成员范围");
    assert.equal(await peerMembers.inputValue(),"all");
    await peerMembers.selectOption("selected");
    await collaboration.getByRole("checkbox",{name:"@测试成员",exact:true}).check();
    await collaboration.getByRole("button",{name:"保存合作设置"}).click();
    await collaboration.waitFor({state:"hidden"});
    await input.fill("@测试成员");
    await chat.getByRole("option",{name:/测试成员/}).waitFor();
    await input.fill("");
    await watchFlight(page);
    const linkedState=await page.request.get(base+"/api/state").then(r=>r.json());
    const target=linkedState.windows.find(w=>w.agent.name==="测试成员").agent.id;
    const partner=page.locator('[data-nav-topic="'+group+'"] [data-remote-id="'+target+'"]');
    await partner.waitFor();
    const origin=await input.boundingBox();
    const endpoint=await partner.boundingBox();
    const linkedStatus=await page.request.post(base+"/api/topics/"+group+"/chat",{
      data:{text:"左侧跨组动画",targets:[member,target]}
    });
    assert.equal(linkedStatus.status(),200);
    await post("左侧跨组动画").waitFor();
    await page.waitForFunction(()=>window.chatFlightFrames.length>=2);
    await page.waitForFunction(()=>!document.querySelector(".chat-envelope-flight"));
    const frames=await page.evaluate(()=>window.chatFlightFrames);
    assert.equal(frames.length,2);
    assert(frames.every(frame=>frameAt(frame[0],origin)));
    assert(frames.some(frame=>frameAt(frame[1],endpoint)));
    const localEnd=await memberRowInGroup.boundingBox();
    assert(frames.some(frame=>frameAt(frame[1],localEnd)));
    const revoke = page.locator('[data-nav-topic="'+group+'"]').getByRole("button",{name:"解除与测试 · 本机的协作"});
    await revoke.click();
    await page.locator('#confirm-action button[value="cancel"]').click();
    assert(await partner.isVisible());
    const unlinked = page.waitForResponse(response=>response.request().method()==="DELETE" &&
      new URL(response.url()).pathname.startsWith("/api/topics/"+group+"/chat/links/"));
    await revoke.click();
    await page.locator('#confirm-action button[value="confirm"]').click();
    assert((await unlinked).ok());
    await revoke.waitFor({state:"detached"});
    await partner.waitFor({state:"detached"});
    await page.locator('.ui-toast[data-kind="success"]').getByText(/已解除与「测试/).waitFor();
    await post("左侧跨组动画").waitFor();
    const groupRow = page.locator('.topic-choice[data-topic="'+group+'"]');
    const branch = groupRow.getByRole("button",{name:/展开|收起/});
    if (await branch.getAttribute("aria-expanded")==="false") await branch.click();
    await page.locator('#project-tabs .tree-agent[data-agent="'+member+'"] .member-name').click();
    await page.locator("#workspace-layout").waitFor({state:"visible"});
    assert((await chat.boundingBox()).width>=360);
    await menu("查看").click();
    await page.getByRole("button", {name:"代码模式"}).click();
    await chat.waitFor({state:"visible"});
    const fileTree=page.getByRole("navigation",{name:"项目文件"});
    const rootFolder=fileTree.getByRole("button",{name:"src",exact:true});
    if(await rootFolder.getAttribute("aria-expanded")==="false")await rootFolder.click();
    await page.route(url=>url.pathname==="/api/workspace/open-folder",async route=>{
      await route.fulfill({status:204});
    });
    const childFolder=fileTree.getByRole("button",{name:"成果 文件",exact:true});
    const expandedBefore=await childFolder.getAttribute("aria-expanded");
    const openedFolder=page.waitForRequest(url=>new URL(url.url()).pathname==="/api/workspace/open-folder");
    await fileTree.getByRole("button",{name:"在本机打开文件夹 成果 文件",exact:true}).click();
    const opening=await openedFolder;
    assert.equal(opening.method(),"POST");
    assert.equal(new URL(opening.url()).searchParams.get("path"),"src/成果 文件");
    assert.equal(await childFolder.getAttribute("aria-expanded"),expandedBefore);
    const settings = page.getByRole("dialog",{name:"工作台设置"});
    await page.locator("#open-settings").click();
    await settings.getByRole("button",{name:"快捷键",exact:true}).click();
    await settings.locator("#settings-section-shortcuts").waitFor();
    await settings.getByRole("button",{name:"关闭配置"}).click();
    await menu("工具").click();
    await page.getByRole("button",{name:"设置",exact:true}).click();
    await settings.getByRole("button",{name:"常规",exact:true}).waitFor();
    await settings.getByRole("button",{name:"关闭配置"}).click();
    const toggle = page.locator("#inspector-panel-action");
    if (await toggle.getAttribute("aria-label")==="收起 Agent") await toggle.click();
    await page.locator("#workspace-layout").waitFor({state:"hidden"});
    await chat.waitFor({state:"visible"});
    await page.setViewportSize({width:690,height:860});
    await menu("查看").click();
    await page.getByRole("button",{name:"协作工作区"}).click();
    const mark=page.locator("#project-collapse");
    const memberRow=page.locator('#project-tabs .tree-agent[data-agent="'+member+'"] .member-name');
    for(let attempt=0;attempt<2;attempt++) {
      if(await mark.getAttribute("aria-expanded")==="false") await mark.click();
      await memberRow.click();
      await page.locator("#workspace-layout").waitFor({state:"visible"});
      await page.locator("#return-to-chat").click();
      await chat.waitFor({state:"visible"});
    }
    assert.equal(await page.locator("#collab-log").count(),0);
    assert.deepEqual(errors,[]);
  } finally {
    await browser.close();
  }
  console.log("PASS Chromium group notes, explicit mentions, pasted images, preview, and linked leaders");
}

run().catch(error => { console.error(error); process.exitCode=1; });
