const { chromium } = require("playwright");
const assert = require("node:assert/strict");
const { readFileSync } = require("node:fs");
const { execFileSync } = require("node:child_process");

const config = JSON.parse(readFileSync(0,"utf8"));
const {base,origin,spki,first,second,topic,card}=config;

async function openWorkbench(page) {
  const frame=page.frameLocator('iframe[title="FF 工作台"]');
  await frame.locator("#topic-shell").waitFor({timeout:25000});
  await frame.locator("#connection[data-state=online]").waitFor({state:"attached",timeout:10000});
  return frame;
}

async function stopPortalWorker(page, origin) {
  const session=await page.context().newCDPSession(page);
  let timeout;
  try {
    const active=new Promise((resolve,reject)=>{
      timeout=setTimeout(()=>reject(new Error("No active portal Service Worker")),5000);
      session.on("ServiceWorker.workerVersionUpdated",({versions})=>{
        const worker=versions.find(version=>version.scriptURL===origin+"/portal/worker.js" && version.status==="activated");
        if(worker)resolve(worker.versionId);
      });
    });
    await session.send("ServiceWorker.enable");
    await session.send("ServiceWorker.stopWorker",{versionId:await active});
  } finally {
    clearTimeout(timeout);
    await session.detach();
  }
}

(async()=>{
  const browser=await chromium.launch({headless:true,executablePath:process.env.CHROME_PATH,
    args:[`--ignore-certificate-errors-spki-list=${spki}`]});
  try {
    const local=await browser.newPage({ignoreHTTPSErrors:true});
    await local.goto(base);
    await local.locator("#topic-shell").waitFor();
    const localView=await local.evaluate(async()=>{
      // Existing local tab stays mounted until a bound remote opens its own view.
      const response=await fetch("/api/events",{method:"HEAD"});
      return response.status;
    });
    assert.ok(localView>=200 && localView<=405);

    const phoneContext=await browser.newContext({viewport:{width:390,height:844},hasTouch:true,ignoreHTTPSErrors:true});
    await phoneContext.addInitScript(()=>{
      if (window!==top)return;
      window.WebSocket=class extends WebSocket {
        constructor(...args){super(...args);window.disconnectPortal=()=>this.close();}
      };
    });
    const phone=await phoneContext.newPage();
    const errors=[];
    phone.on("pageerror",error=>errors.push(error.message));
    phone.on("console",message=>{if(message.type()==="error") errors.push(message.text());});
    if(process.env.FF_RTC_PROBE){
      await phone.addInitScript(()=>{
        if(window!==top)return;
        document.addEventListener("DOMContentLoaded",()=>{
          const label=document.querySelector("#loading span:last-child");
          if(label)new MutationObserver(()=>console.log("gate-step",label.textContent)).observe(label,{childList:true});
        });
      });
      phone.on("console",m=>{if(m.text().startsWith("gate-step"))console.log(m.text());});
    }
    await phone.goto(origin+"/portal");
    assert.equal((await phone.request.get(origin+"/portal/app")).status(),401);
    assert.equal((await phone.request.get(origin+"/api/state")).status(),401);
    const phoneView=phone.waitForResponse(response=>response.url()===origin+"/api/page" && response.request().method()==="POST");
    // Preserve the original gate failure if teardown also rejects the pending page request.
    phoneView.catch(()=>{});
    await phone.goto(origin+"/portal#"+first.code);
    let phoneApp;
    try { phoneApp=await openWorkbench(phone); }
    catch(error){ throw new Error("Portal failed: "+await phone.locator("#result").textContent()+"; browser errors: "+errors.length); }
    await phoneApp.getByRole("navigation",{name:"手机工作区"}).waitFor();
    const input=phoneApp.locator("#group-chat-input");
    assert.equal(new URL(await phone.locator("iframe").getAttribute("src"),origin).pathname,"/portal/app");
    assert(await input.evaluate(()=>!!navigator.serviceWorker.controller));
    await input.fill("worker-synthetic");
    const png=Buffer.from("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=","base64");
    await phoneApp.locator('[aria-label="消息工具"] input[type=file]').setInputFiles({name:"fixture.png",mimeType:"image/png",buffer:png});
    await phoneApp.locator(".chat-send:visible").click();
    await phoneApp.getByRole("button",{name:/关闭.*选择/}).click();
    await phoneApp.getByText("仅发群聊",{exact:true}).click();
    const image=phoneApp.locator('.chat-image img[src^="/api/"]').first();
    await image.waitFor();
    await image.evaluate(el=>el.decode());
    assert((await image.getAttribute("src")).startsWith("/api/"));
    const downloaded=await image.evaluate(async img=>{
      const response=await fetch(img.src.split("?")[0]);
      return Array.from(new Uint8Array(await response.arrayBuffer()));
    });
    assert.deepEqual(downloaded,Array.from(png));
    await phone.evaluate(()=>window.disconnectPortal());
    await phone.getByRole("button",{name:"重新连接"}).click();
    await openWorkbench(phone);
    assert.equal(await input.evaluate(async(_,id)=>{
      const posts=await (await fetch("/api/topics/"+id+"/chat")).json();
      return posts.filter(post=>post.text==="worker-synthetic").length;
    },topic),1);
    console.log("PASS Worker /portal/app, inline PNG, exact attachment bytes, reconnect without replay");
    await stopPortalWorker(phone,origin);
    assert.equal(await phoneApp.locator("#topic-shell").evaluate(()=>fetch("/api/state").then(response=>response.status)),200);
    const upload=await phoneApp.locator("#topic-shell").evaluate(async(_,{windowId,view})=>{
      const form=new FormData();
      const id=crypto.randomUUID().replaceAll("-","");
      form.set("id",id);
      form.set("text","来自手机的中文附件");
      form.append("files",new File([new Uint8Array(75_000).fill(157)],"手机附件.png",{type:"image/png"}));
      const encoded=new Response(form);
      const path=`/api/windows/${windowId}/messages`;
      const headers={"X-FF-View":view,"Content-Type":encoded.headers.get("Content-Type")};
      const response=await fetch(path,{method:"POST",headers,body:await encoded.arrayBuffer()});
      const reply=await response.json();
      if (!response.ok) return {status:response.status,reply};
      const original=await fetch(`${path}/${id}/files/0`,{headers:{"X-FF-View":view}});
      const bytes=new Uint8Array(await original.arrayBuffer());
      return {status:response.status,received:reply.id===id,matching:original.ok && bytes.length===75_000 && bytes.every(byte=>byte===157)};
    },{windowId:config.window,view:await (await phoneView).json()});
    assert.deepEqual(upload,{status:200,received:true,matching:true});
    await local.getByRole("heading",{name:"本机界面已锁定"}).waitFor();
    assert.equal(await local.locator("#topic-shell").count(),0);
    assert.equal((await local.request.get(base+"/api/state")).status(),423);
    await phoneApp.getByRole("button",{name:"解除主电脑锁屏"}).click();
    await local.locator("#topic-shell").waitFor();

    const computer=await browser.newPage({ignoreHTTPSErrors:true});
    const remoteView=computer.waitForResponse(response=>response.url()===origin+"/api/page" && response.request().method()==="POST");
    remoteView.catch(()=>{});
    await computer.goto(origin+"/portal");
    await computer.locator("#file").setInputFiles(second);
    await computer.waitForFunction(()=>document.getElementById("code").value.length>20);
    await computer.getByRole("button",{name:"连接工作台"}).click();
    const computerApp=await openWorkbench(computer);
    await computerApp.locator("#open-settings").click();
    await computerApp.locator("#settings-category-connection").click();
    await computerApp.getByText("信令服务器",{exact:true}).first().waitFor();
    await computerApp.locator("#settings-category-devices").click();
    if(process.env.FF_RTC_PROBE){
      const details=computerApp.locator(".remote-device-row details").first();
      await details.locator("summary").click();
      const route=await details.evaluate(async element=>{
        const devices=(await (await fetch("/api/access/devices")).json()).devices;
        return devices.filter(d=>d.online).map(d=>d.diagnostic);
      });
      assert(route.length>=1);
      for(const d of route){
        assert.match(d.traceId,/^[a-f0-9]{8}$/i);
        assert.match(d.transport,/^(direct-lan|direct-wan|turn-relay|unknown|encrypted-relay)$/);
        assert.doesNotMatch(JSON.stringify(d),/candidate:|[.]local|[0-9]+[.][0-9]+[.]|password|token|credential|sdp/i);
        assert(!["worker_error","unavailable"].includes(d.reason));
        assert(d.counts || ["unsupported_rtc","relay_only","no_candidates","gather_timeout"].includes(d.reason));
        if(d.counts)assert(d.gatherMs<=5500 && d.answerMs>=d.gatherMs);
        console.log("Portal diagnostic",JSON.stringify(d));
      }
      for(const colorScheme of ["light","dark"]){
        await computer.emulateMedia({colorScheme});
        await computer.waitForTimeout(400);
        await computer.screenshot({path:require("node:path").join(process.env.FF_RTC_PROBE,"devices-"+colorScheme+".png")});
      }
    }
    await computerApp.getByRole("button",{name:"生成一次性钥匙"}).click();
    await computerApp.getByRole("img",{name:"扫描二维码绑定远程设备"}).waitFor();
    await computerApp.getByRole("button",{name:"导出 .ffkey"}).waitFor();
    assert.equal(await computerApp.getByRole("button",{name:"保存锁屏码"}).count(),0);
    await computerApp.getByRole("button",{name:"关闭配置"}).click();
    await phoneApp.locator("#connection[data-state=online]").waitFor({state:"attached"});
    await local.getByRole("heading",{name:"本机界面已锁定"}).waitFor();
    await local.getByLabel("锁屏码",{exact:true}).fill("4411");
    await local.getByRole("button",{name:"解锁",exact:true}).click();
    await local.locator("#topic-shell").waitFor();

    const decision=await computerApp.locator("#topic-shell").evaluate(async(_,args)=>{
      const path=`/api/topics/${args.topic}/confirmations/${args.card}/decide`;
      const response=await fetch(path,{method:"POST",headers:{"Content-Type":"application/json","X-FF-View":args.view},
        body:JSON.stringify({decision:"confirm"})});
      return {status:response.status,value:await response.json()};
    },{topic,card,view:await (await remoteView).json()});
    assert.equal(decision.status,200);
    assert.equal(decision.value.status,"completed");
    await computer.reload();
    await openWorkbench(computer);
    await local.getByRole("heading",{name:"本机界面已锁定"}).waitFor();
    execFileSync(config.unlock[0],config.unlock.slice(1),{stdio:"pipe",timeout:12000});
    await local.locator("#topic-shell").waitFor();
    const used=await browser.newPage({ignoreHTTPSErrors:true});
    await used.goto(origin+"/portal#"+first.code);
    // The consumed room is gone. The gate deliberately does not disclose its prior state.
    await used.locator("#result").filter({hasText:"未能通过信令连接主电脑，请检查网络、主电脑在线状态和配对码有效期。"}).waitFor({timeout:40000});
    assert.equal((await used.request.get(origin+"/portal/app")).status(),401);
    assert.equal(await used.locator("iframe").count(),0);
    console.log("PASS static gate, key rotation, multi-device coexistence, remote approval, privacy DOM removal and three unlock paths");
  } finally {await browser.close();}
})().catch(error=>{console.error(error);process.exitCode=1;});
