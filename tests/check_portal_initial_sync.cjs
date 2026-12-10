// Serve the real Portal and built workbench with controlled snapshot, chat and SSE responses.
const assert = require("node:assert/strict");
const { createServer } = require("node:http");
const { readFileSync } = require("node:fs");
const { join, resolve, extname } = require("node:path");
const { chromium } = require("playwright");

const dist = resolve(process.argv[2]);
const portal = resolve(__dirname, "../src/FF.AgentCollaboration.Signaling/PortalAssets");
const topic = "a".repeat(32), project = "D:\\project";
const clients = new Set();
const event = () => { for (const stream of clients) stream.write("data: state\n\n"); };
const requests = [];
const snapshots = [];
let hold = true, holdSnapshot = false;
const body = readFileSync(join(portal,"client.js"),"utf8") + `
  connect=async()=>({
    credential:"fixture",
    tunnel:{closed:new AbortController(),socket:{close(){}}}
  });
  bindPortalWorker=async()=>{};
  window.testOpen=()=>open("fixture");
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
  if(path==="/api/events") {
    response.writeHead(200,{"Content-Type":"text/event-stream","Cache-Control":"no-store"});
    clients.add(response);
    response.on("close",()=>clients.delete(response));
    return response.write("data: state\n\n");
  }
  if(path==="/api/initialize") return json(response,{initialized:true});
  if(path==="/api/state") {
    const send=()=>json(response,{project,projects:[project],windows:[],timeline:[],
      timelineTopic:url.searchParams.get("topic"),topics:[{id:topic,project,name:"远程测试组",status:"active",activity:"idle"}]});
    if(holdSnapshot) { snapshots.push(send); return; }
    return send();
  }
  if(path===`/api/topics/${topic}/chat`) {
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
    const page=await browser.newPage({viewport:{width:390,height:844}});
    const errors=[];
    page.on("pageerror",error=>errors.push(error.message));
    page.setDefaultTimeout(7000);
    await page.goto(`http://127.0.0.1:${server.address().port}/portal`);
    const frame=page.frameLocator("iframe"), mask=page.locator("#loading");
    await page.evaluate(()=>{void window.testOpen();});
    await mask.waitFor();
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
    await frame.locator("body").evaluate(()=>{
      window.addEventListener("ff:state-changed",()=>{document.body.dataset.fixtureNotified="true";},{once:true});
    });
    holdSnapshot=true;
    event();
    await frame.locator('body[data-fixture-notified="true"]').waitFor({state:"attached"});
    json(first,[message(1,"首轮较旧的数据")]);
    const trailing=await nextResponse("trailing update");
    assert(await mask.isVisible(),"the older response withdrew the loading mask");
    json(trailing,[message(2,"首屏最新消息")]);
    const latestSnapshot=await nextResponse("scoped workbench snapshot",snapshots);
    await frame.getByText("首屏最新消息",{exact:true}).waitFor({state:"attached"});
    assert(await mask.isVisible(),"the chat was ready but a workbench snapshot was still pending");
    holdSnapshot=false;
    latestSnapshot();
    snapshots.splice(0).forEach(send=>send());
    await mask.waitFor({state:"hidden"});
    await frame.getByText("首屏最新消息",{exact:true}).waitFor();
    const input=frame.getByRole("textbox",{name:"群聊消息"});
    await input.fill("未发送草稿");

    await page.evaluate(()=>{void window.testReconnect();});
    const reconnect=await nextResponse("reconnect");
    assert(await mask.isVisible(),"reconnect displayed the previous document before syncing");
    json(reconnect,{error:"fixture transient failure"},503);
    const retry=await nextResponse("chat retry");
    assert(await mask.isVisible(),"a failed chat response withdrew the loading mask");
    hold=false;
    json(retry,[message(3,"重连后的新消息")]);
    await mask.waitFor({state:"hidden"});
    await frame.getByText("重连后的新消息",{exact:true}).waitFor();
    assert.equal(await input.inputValue(),"未发送草稿");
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
