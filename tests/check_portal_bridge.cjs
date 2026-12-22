// check_remote_portal.py <workbench> <signal> --proxy-tls --bridge
const {chromium}=require("playwright");
const assert=require("node:assert/strict");
const fs=require("node:fs");
const {origin,first,second,topic,spki,terminalId}=JSON.parse(fs.readFileSync(0,"utf8"));
(async()=>{
  const browser=await chromium.launch({executablePath:process.env.CHROME_PATH,
    args:["--ignore-certificate-errors-spki-list="+spki]});
  try {
    const context=await browser.newContext({viewport:{width:390,height:844},hasTouch:true,ignoreHTTPSErrors:true});
    const page=await context.newPage();
    const leaks=[],errors=[];
    page.on("request",r=>{const u=new URL(r.url());if(u.pathname.startsWith("/api/"))leaks.push(r.method());});
    page.on("pageerror",e=>errors.push(e.name));
    page.on("console",m=>{if(/Content Security Policy/i.test(m.text()))errors.push("CSP");});
    await page.addInitScript(()=>{
      Object.defineProperty(navigator,"serviceWorker",{value:undefined});
      Object.defineProperty(window,"RTCPeerConnection",{value:undefined});
      window.requests=[];
      addEventListener("message",e=>{
        const m=e.data;
        if(m?.type==="portal-socket"){
          requests.push(["SOCKET",m.path]);
        }
        if(m?.type==="portal-bridge" || m?.type==="portal-attachment")requests.push([m.method??"POST",m.path]);
      });
      const post=MessagePort.prototype.postMessage;
      MessagePort.prototype.postMessage=function(data,...args) {
        if(data?.type==="socket-data" && typeof data.data==="string" && data.data.includes("replayThrough"))window.replayed=true;
        return post.call(this,data,...args);
      };
      const WS=WebSocket;
      window.WebSocket=class extends WS {constructor(...args){super(...args);window.connection=this;}};
    });
    async function ready() {
      const frame=page.frameLocator("iframe");
      try {
        await frame.locator("#group-chat-input").waitFor({timeout:35000});
        await page.locator("#loading").waitFor({state:"hidden"});
      }catch{
        console.log("gate",await page.locator("#result").textContent(),errors,leaks);
        throw new Error("bridge did not start");
      }
      assert.equal(new URL(await page.locator("iframe").getAttribute("src"),origin).pathname,"/portal/bridge");
      return frame;
    }
    page.setDefaultTimeout(12000);
    for(const [missing,hint] of [["crypto","WebCrypto"],["WebSocket","流式传输"],["isSecureContext","HTTPS"]]) {
      const blocked=await context.newPage();
      let attempts=0;
      blocked.on("websocket",()=>attempts++);
      await blocked.addInitScript(key=>Object.defineProperty(window,key,{value:undefined}),missing);
      await blocked.goto(origin+"/portal");
      await blocked.evaluate(code=>location.hash=code,first.code);
      await blocked.locator("#result").filter({hasText:hint}).waitFor({timeout:7000});
      assert.equal(attempts,0);
      await blocked.close();
    }
    console.log("PASS missing crypto, WebSocket and insecure context leave ticket unused");
    await page.goto(origin+"/portal");
    await page.evaluate(code=>location.hash=code,first.code);
    const frame=await ready();
    assert.equal(new URL(page.url()).hash,"");
    const input=frame.locator("#group-chat-input");
    const stale=await input.evaluate(()=>new Promise(resolve=>{
      const {port1,port2}=new MessageChannel();
      port1.onmessage=e=>{resolve(e.data.type);port1.close();};
      parent.postMessage({type:"portal-bridge",tab:"former-tab",method:"GET",path:"/api/state"},location.origin,[port2]);
    }));
    assert.equal(stale,"error");
    assert.equal(await input.evaluate(()=>fetch("/api/agent/engine-catalog").then(r=>r.status)),403);
    console.log("PASS stale tab and remote agent route rejected");
    await input.fill("bridge-synthetic");
    const png=Buffer.from("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=","base64");
    await frame.locator('[aria-label="消息工具"] input[type=file]').setInputFiles({name:"fixture.png",mimeType:"image/png",buffer:png});
    await frame.locator(".chat-send:visible").click();
    await frame.getByRole("button",{name:/关闭.*选择/}).click();
    await frame.getByText("仅发群聊",{exact:true}).click();
    const image=frame.locator('.chat-image img[src^="blob:"]').first();
    await image.waitFor();
    await image.evaluate(el=>el.decode());
    assert((await image.getAttribute("src")).startsWith("blob:"));
    const status=await input.evaluate(async(_,topic)=>{
      const rows=await (await fetch("/api/topics/"+topic+"/chat")).json();
      const post=rows.find(p=>p.text==="bridge-synthetic");
      const url="/api/topics/"+topic+"/chat/"+post.id+"/attachments/"+post.attachments[0].key;
      const file=await (await fetch(url)).arrayBuffer();
      return [Array.from(new Uint8Array(file)),(await fetch("/api/access/devices/key",{method:"POST"})).status,
        await fetch("/outside").then(()=>false,()=>true)];
    },topic);
    assert.deepEqual(status,[Array.from(png),403,true]);
    console.log("PASS mobile chat, encrypted attachment, inline preview, denied no-view and non-API");
    await frame.getByRole("button",{name:"成员与终端"}).tap();
    await frame.locator(".mobile-agent-open:visible").first().waitFor();
    if(terminalId) {
      await frame.locator('[data-mobile-agent="'+terminalId+'"] .mobile-agent-open').tap();
      await page.waitForFunction(id=>requests.some(([m,path])=>m==="SOCKET" && path.startsWith("/api/windows/"+id+"/terminal?")),terminalId);
      await page.waitForFunction(()=>window.replayed===true);
      console.log("PASS mobile opens synthetic ConPTY and reads replay through PortalSocket");
    }
    await frame.getByRole("button",{name:"群聊",exact:true}).tap();
    await input.fill("keep-draft");
    await page.evaluate(()=>window.connection.close());
    await page.locator("#gate").waitFor();
    // A different tab on the same origin may have paired with another host.
    await page.evaluate(()=>localStorage.setItem("ff-portal-credential-v1","different-tab"));
    await page.locator("#pair button").click();
    await ready();
    assert.equal(await input.inputValue(),"keep-draft");
    const requests=await page.evaluate(()=>requests);
    assert.equal(requests.filter(([method,path])=>method==="POST" && path.endsWith("/chat")).length,1);
    assert(requests.filter(([,path])=>path.startsWith("/api/events?")).length>=2);
    console.log("PASS reconnect, draft, SSE and no write replay");
    const other=await browser.newPage({ignoreHTTPSErrors:true});
    await other.addInitScript(()=>Object.defineProperty(navigator,"serviceWorker",{value:{
      register:()=>Promise.reject(new Error("disabled")),addEventListener(){}
    }}));
    await other.goto(origin+"/portal");
    await other.evaluate(code=>location.hash=code,JSON.parse(fs.readFileSync(second)).code);
    const controller=other.frameLocator("iframe");
    await controller.locator("#topic-shell").waitFor();
    await controller.locator("#group-chat-input").fill("incoming-SSE");
    await controller.locator(".chat-send:visible").click();
    await controller.getByText("仅发群聊",{exact:true}).click();
    await frame.getByText("incoming-SSE",{exact:true}).first().waitFor();
    await controller.locator("#open-settings").click();
    await controller.locator("#settings-category-devices").click();
    const revoke=controller.locator(".remote-device-row").filter({hasText:"手机"}).getByRole("button",{name:"吊销",exact:true});
    other.on("dialog",d=>d.accept());
    await revoke.click();
    await controller.getByRole("button",{name:"确认吊销"}).click();
    await page.locator("#gate").waitFor({timeout:12000});
    assert(await page.locator("iframe").isHidden());
    assert.equal(await input.evaluate(()=>fetch("/api/state").then(r=>r.status)),502);
    assert.deepEqual(leaks,[]);assert.deepEqual(errors,[]);
    console.log("PASS rejected SW, second device, revoke and no business API on signaling HTTP");
  } finally {await browser.close();}
})().catch(e=>{console.error(e.message.slice(0,500).replace(/https?:[^ ]+/g,"[URL]"));process.exitCode=1;});
