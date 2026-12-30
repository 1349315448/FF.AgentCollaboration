// Serve the real Portal and built workbench with controlled snapshot, chat and SSE responses.
const assert = require("node:assert/strict");
const { createServer } = require("node:http");
const { readFileSync } = require("node:fs");
const { join, resolve, extname } = require("node:path");
const { chromium } = require("playwright");

const dist = resolve(process.argv[2]);
const delayed=process.argv.includes("--late-events");
const proof=delayed?undefined:process.argv[3];
if(proof)require("node:fs").mkdirSync(proof,{recursive:true});
const portal = resolve(__dirname, "../src/FF.AgentCollaboration.Signaling/PortalAssets");
const topic = "a".repeat(32), project = "D:\\project";
const secondTopic="b".repeat(32), secondProject="D:\\second";
let currentProject=project, projectWrites=0;
const clients = new Set();
let revision=0, stateReads=0, chatReads=0, subscriptions=0;
function change(scope, target=null, skip=0) {
  const from=revision+skip;
  revision=from+1;
  for(const stream of clients)stream.write("data: "+JSON.stringify({epoch:"host",revision,from,scope,topic:target})+"\n\n");
}
const event = () => { for (const stream of clients) stream.write("data: state\n\n"); };
const requests = [];
const snapshots = [];
let hold = true, holdSnapshot = false;
const body = readFileSync(join(portal,"client.js"),"utf8") + `
  window.routes=[];
  connect=async(_,relay)=>{
    window.routes.push(relay);
    return {credential:"fixture",tunnel:{closed:new AbortController(),socket:{close(){}},
      canRtc:true,rtcChannel:!relay,probe:async()=>{}}};
  };
  bindPortalWorker=async()=>{};
  window.testOpen=()=>open("fixture");
  window.testChunk=path=>{
    const pending=new Map();
    Tunnel.prototype.route.call({seq:0,entries:pending,send:async()=>{},onLoadRequest:active.onLoadRequest},
      {path,method:"GET"},{postMessage(){},close(){}},false);
    pending.get(1)({type:"response",status:200,staticBytes:384*1024});
    pending.get(1)({type:"data",data:btoa("x".repeat(192*1024))});
  };
  window.testReconnect=()=>{
    const releaseBrowser=active.releaseBrowser;
    active.closed.abort();
    active=undefined;
    iframe.hidden=true;
    return open("fixture",false,releaseBrowser);
  };
`;
const mimes={".html":"text/html",".js":"text/javascript",".css":"text/css",".svg":"image/svg+xml"};
function json(response,value,status=200) {
  response.writeHead(status,{"Content-Type":"application/json","Cache-Control":"no-store"});
  response.end(JSON.stringify(value));
}
function message(n,text) {
  return {id:String(n).padStart(32,"0"),topic,source:"workbench-user",sender:"用户",kind:"post",
    text,createdAt:`2026-12-10T00:00:0${n}Z`,receipts:[],attachments:[]};
}
const server=createServer((request,response)=>{
  const url=new URL(request.url,"http://127.0.0.1");
  const path=url.pathname;
  if(path==="/api/page") return json(response,"test-page");
  if(path==="/api/events/revision")return json(response,{epoch:"host",revision});
  if(path==="/api/events") {
    subscriptions++;
    assert.equal(url.searchParams.get("scoped"),"1");
    response.writeHead(200,{"Content-Type":"text/event-stream","Cache-Control":"no-store"});
    clients.add(response);
    response.on("close",()=>clients.delete(response));
    if(delayed){response.flushHeaders();return;}
    return response.write("retry: 100\ndata: "+(revision ? JSON.stringify({epoch:"host",revision,from:-1,scope:"both"}) : "state")+"\n\n");
  }
  if(path==="/api/initialize") return json(response,{initialized:true});
  if(path==="/api/project" && request.method==="PUT") {
    let body="";
    request.on("data",chunk=>body+=chunk);
    request.on("end",()=>{
      currentProject=JSON.parse(body).path;
      projectWrites++;
      json(response,{project:currentProject});
    });
    return;
  }
  if(path===`/api/topics/${secondTopic}/chat`)
    return json(response,[{...message(6,"第二项目的消息"),topic:secondTopic}]);
  if(path==="/api/state") {
    stateReads++;
    const send=()=>json(response,{project:currentProject,projects:[project,secondProject],windows:[],timeline:[],
      timelineTopic:url.searchParams.get("topic"),topics:[
        {id:topic,project,name:"远程测试组",status:"active",activity:"idle"},
        {id:secondTopic,project:secondProject,name:"第二项目",status:"active",activity:"idle"}]});
    if(holdSnapshot) { snapshots.push(send); return; }
    return send();
  }
  if(path===`/api/topics/${topic}/chat`) {
    chatReads++;
    if(hold) { requests.push(response); return; }
    return json(response,[message(3,"重连后的新消息")]);
  }
  if(path.startsWith("/api/")) return json(response,{error:"fixture"},404);
  try {
    const root=path.startsWith("/portal/") && path!=="/portal/app" ? portal : dist;
    const name=path==="/portal" || path==="/portal/app" ? "index.html" : path.replace(/^\/?(?:portal\/)?/,"");
    const filename=join(path==="/portal"?portal:root,name);
    const content=path==="/portal/client.js" ? body : readFileSync(filename);
    response.writeHead(200,{"Content-Type":mimes[extname(filename)]??"application/octet-stream"});
    response.end(content);
  } catch {
    response.statusCode=404;
    response.end();
  }
});

(async()=>{
  await new Promise(resolve=>server.listen(0,"127.0.0.1",resolve));
  const browser=await chromium.launch({executablePath:process.env.CHROME_PATH});
  try {
    const page=await browser.newPage({viewport:{width:390,height:844},hasTouch:true});
    // Observe actual SSE arrival, without depending on an implementation-specific UI event.
    await page.addInitScript(()=>{
      const Native=window.EventSource;
      window.EventSource=class extends Native{
        constructor(url,options){
          super(url,options);
          if(new URL(url,location.href).pathname==="/api/events")
            this.addEventListener("message",()=>{window.fixtureMessages=(window.fixtureMessages||0)+1;});
        }
      };
    });
    const errors=[];
    page.on("pageerror",error=>errors.push(error.message));
    page.setDefaultTimeout(7000);
    await page.goto(`http://127.0.0.1:${server.address().port}/portal`);
    const frame=page.frameLocator("iframe"), mask=page.locator("#loading");
    let releaseNavigation;
    if(proof){
      const held=new Promise(resolve=>{releaseNavigation=resolve;});
      await page.route("**/portal/app?*",async r=>{await held;await r.continue();});
    }
    if(delayed)hold=false;
    await page.evaluate(()=>{void window.testOpen();});
    if(delayed){
      const start=Date.now();
      await frame.getByText("重连后的新消息",{exact:true}).waitFor({timeout:25000});
      await mask.waitFor({state:"hidden",timeout:3000});
      console.log("first paint ms",Date.now()-start,stateReads,chatReads);
      assert.equal(subscriptions,1);
      await page.waitForTimeout(35500);
      assert.equal(await frame.locator("body").evaluate(()=>window.fixtureMessages||0),0);
      const states=stateReads,chats=chatReads;
      change("chat",topic);
      async function until(test){
        for(let i=0;i<150 && !test();i++)await page.waitForTimeout(50);
        assert(test());
      }
      await until(()=>stateReads>states && chatReads>chats);
      await page.waitForTimeout(450);
      const before=chatReads;
      change("chat",topic);
      await until(()=>chatReads>before);
      assert.equal(subscriptions,1);
      assert.deepEqual(errors,[]);
      console.log("PASS 35s+ delayed first SSE, full refresh then scoped update",stateReads,chatReads);
      return;
    }
    await mask.waitFor();
    if(proof){
      await page.locator("#transfer").waitFor();
      assert.equal(await mask.locator("output").textContent(),"");
      await page.screenshot({path:join(proof,"unknown.png")});
      await page.evaluate(()=>window.testChunk("/assets/test.js"));
      assert.equal(await mask.locator("output").textContent(),"50%");
      await page.screenshot({path:join(proof,"download.png")});
      const phase=async (word,name)=>{
        await mask.getByText(word,{exact:false}).waitFor();
        assert.equal(await mask.locator("output").textContent(),"");
        assert.equal(await mask.locator("progress").getAttribute("value"),null);
        await page.screenshot({path:join(proof,name+".png")});
      };
      await page.evaluate(()=>window.testChunk("/api/state?recent=30"));
      await phase("同步工作台","state");
      assert.equal(await mask.locator("button").count(),0);
      await page.getByRole("button",{name:"切换为中继连接"}).tap();
      await page.getByRole("button",{name:"切换为 WebRTC"}).waitFor();
      await phase("加载工作台","relay");
      await page.getByRole("button",{name:"切换为 WebRTC"}).tap();
      await page.getByRole("button",{name:"切换为中继连接"}).waitFor();
      await phase("加载工作台","direct");
      assert.deepEqual(await page.evaluate(()=>window.routes),[false,true,false]);
      await page.evaluate(t=>window.testChunk("/api/topics/"+t+"/chat"),topic);
      await phase("同步群聊","chat");
      releaseNavigation();
    }
    await frame.locator("#topic-shell").waitFor({state:"attached"});
    async function nextResponse(stage, queue=requests) {
      await new Promise((resolve,reject)=>{
        const timeout=setTimeout(()=>{clearInterval(poll);reject(new Error(stage + ": no request"));},7000);
        const poll=setInterval(()=>{if(queue.length){clearInterval(poll);clearTimeout(timeout);resolve();}},15);
      });
      return queue.shift();
    }
    const first=await nextResponse("initial");
    assert(await mask.isVisible());
    const frameBody=frame.locator("body");
    async function notify(){
      const count=await frameBody.evaluate(()=>window.fixtureMessages);
      event();
      // The cold-start iframe can still be hidden and have no animation frames.
      for(let i=0;i<100;i++){
        if(await frameBody.evaluate(()=>window.fixtureMessages)>count)return;
        await page.waitForTimeout(40);
      }
      throw Error("no SSE received; prior messages="+count+", server streams="+clients.size);
    }
    holdSnapshot=true;
    await notify();
    json(first,[message(1,"首轮较旧的数据")]);
    const trailing=await nextResponse("trailing update");
    assert(await mask.isVisible(),"the older response withdrew the loading mask");
    json(trailing,[message(2,"首屏最新消息")]);
    const latestSnapshot=await nextResponse("scoped workbench snapshot",snapshots);
    await frame.getByText("首屏最新消息",{exact:true}).waitFor({state:"attached"});
    assert(await mask.isVisible(),"the chat was ready but a workbench snapshot was still pending");
    // Another SSE arrives after the chat queue drained, while the snapshot is still pending.
    await notify();
    holdSnapshot=false;
    latestSnapshot();
    snapshots.splice(0).forEach(send=>send());
    const late=await nextResponse("late chat notification");
    assert(await mask.isVisible(),"snapshot completed before queued chat read");
    json(late,[message(4,"最后一条更新")]);
    await mask.waitFor({state:"hidden"});
    await frame.getByText("最后一条更新",{exact:true}).waitFor();
    const input=frame.getByRole("textbox",{name:"群聊消息"});
    await input.fill("未发送草稿");

    holdSnapshot=true;
    const beforeReuse=subscriptions;
    await page.evaluate(()=>{void window.testReconnect();});
    const sendState=await nextResponse("reused state",snapshots);
    assert(!(await mask.isVisible()),"warm reconnect does not cover the existing document");
    assert(await input.isVisible(),"group chat composer stays visible during warm reconnect");
    await input.fill("未发送草稿-可编辑");
    assert.equal(await input.inputValue(),"未发送草稿-可编辑");
    await input.fill("未发送草稿");
    holdSnapshot=false;
    sendState();
    snapshots.splice(0).forEach(send=>send());
    const reconnect=await nextResponse("reconnect");
    assert(!(await mask.isVisible()),"warm reconnect keeps existing document visible while revalidating");
    json(reconnect,{error:"fixture transient failure"},503);
    const retry=await nextResponse("chat retry");
    assert(!(await mask.isVisible()),"a failed warm chat refresh keeps the existing document visible");
    hold=false;
    json(retry,[message(3,"重连后的新消息")]);
    await frame.getByText("重连后的新消息",{exact:true}).waitFor();
    assert.equal(await input.inputValue(),"未发送草稿");
    assert.equal(subscriptions,beforeReuse+1,"one new event stream per reused iframe");
    await frame.locator(".activity-toggle.activity-small").click();
    await frame.locator(".activity-shade").waitFor();
    await frame.locator(".mobile-navigation").getByText("成员与终端",{exact:true}).click();
    assert.equal(await frame.locator(".chat-activity,.activity-shade").count(),0);
    await frame.locator(".mobile-navigation").getByText("小组",{exact:true}).click();
    hold=true;
    await frame.locator(".mobile-navigation").getByText("群聊",{exact:true}).click();
    const resumed=await nextResponse("mobile tab resume");
    await frame.locator(".chat-sync-bar").waitFor();
    json(resumed,[message(5,"切回最新消息")]);
    await frame.locator(".chat-sync-bar").waitFor({state:"hidden"});
    await frame.getByText("切回最新消息",{exact:true}).waitFor();
    assert.equal(await frame.locator(".activity-shade").count(),0);
    assert.equal(await input.inputValue(),"未发送草稿");
    await frame.locator("#project-switcher-trigger").tap();
    const row=frame.locator(".project-popover-item").filter({hasText:"second"});
    const box=await row.boundingBox();
    await page.touchscreen.tap(box.x+1,box.y+box.height/2);
    await frame.getByText("第二项目的消息",{exact:true}).waitFor();
    assert.equal(projectWrites,1);
    await frame.locator("#project-switcher-trigger").tap();
    await frame.locator(".project-popover-item").first().locator(".row-actions-trigger").tap();
    await frame.locator(".project-popover .row-actions:popover-open").waitFor();
    assert.equal(projectWrites,1);
    await page.keyboard.press("Escape");
    await page.setViewportSize({width:1280,height:800});
    const trigger=frame.locator("#project-switcher-trigger");
    if(await trigger.getAttribute("aria-expanded")==="false")await trigger.click();
    hold=false;
    await frame.locator(".project-popover-item").first().click({position:{x:1,y:12}});
    await frame.getByText("重连后的新消息",{exact:true}).waitFor();
    assert.equal(projectWrites,2);
    console.log("PASS single tap and single click switch projects, separate actions menu");
    await page.waitForTimeout(500);
    async function check(trigger,state,chat) {
      const before=[stateReads,chatReads];
      await trigger();
      await page.waitForTimeout(600);
      assert.deepEqual([stateReads-before[0],chatReads-before[1]],[state,chat]);
    }
    await check(()=>change("both",topic),1,1); // legacy stream upgrades
    await check(()=>change("state"),1,0);
    await check(()=>change("chat",secondTopic),0,0);
    await check(()=>change("chat",topic),0,1);
    await check(()=>change("state",null,1),1,1);
    const count=subscriptions;
    await check(()=>{for(const client of clients)client.end();},1,1);
    assert.ok(subscriptions>count);
    revision++;
    await frame.locator("body").evaluate(()=>document.dispatchEvent(new Event("visibilitychange")));
    await page.waitForTimeout(650);
    assert.ok(subscriptions>count+1,"resume detects missing revision");
    console.log("PASS scoped state/chat, topic isolation, revision gap, SSE reconnect and resume");
    assert.deepEqual(errors,[]);
    console.log("PASS phone Portal waits for fresh chat on cold start and reconnect, including trailing SSE sync and draft preservation");
  } finally {
    await browser.close();
    server.closeAllConnections();
    server.close();
  }
})().catch(error=>{
  console.error(error);
  server.closeAllConnections();
  server.close();
  process.exitCode=1;
});
