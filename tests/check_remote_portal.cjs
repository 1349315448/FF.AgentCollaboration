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
        constructor(...args){super(...args);window.disconnectPortal=()=>this.close();
          const start=performance.now();
          this.addEventListener("close",e=>{
            (window.closes??=[]).push([e.code,Math.round(performance.now()-start)]);
          });}
      };
    });
    if(process.env.FF_RTC_PROBE)await phoneContext.addInitScript(()=>{
      if(window!==top)return;
      window.stats={max:0,rx:0,tx:0};
      const create=RTCPeerConnection.prototype.createDataChannel;
      RTCPeerConnection.prototype.createDataChannel=function(...args){
        const dc=create.apply(this,args);
        const send=dc.send.bind(dc);
        dc.send=packet=>{
          stats.max=Math.max(stats.max,packet.byteLength);
          stats.tx+=packet.byteLength;
          send(packet);
        };
        dc.addEventListener("message",e=>{
          stats.rx+=e.data.byteLength;
          stats.max=Math.max(stats.max,e.data.byteLength);
        });
        return dc;
      };
    });
    if(process.env.FF_RTC_SILENT)await phoneContext.addInitScript(()=>{
      if(window!==top)return;
      RTCDataChannel.prototype.send=function(){window.silencedAt=performance.now();};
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
    if(process.env.FF_RTC_SILENT){
      const elapsed=await phone.evaluate(()=>performance.now()-window.silencedAt);
      assert(elapsed>=2450 && elapsed<18000);
      const path=await input.evaluate(async()=> (await (await fetch("/api/access/devices")).json()).devices.find(d=>d.online).diagnostic);
      assert.equal(path.reason,"dc_probe_timeout");
      assert.equal(path.transport,"encrypted-relay");
      console.log("PASS silent RTC -> live relay",elapsed,"ms",path.reason);
      return;
    }
    if(process.env.FF_RTC_PROBE){
      const js=await input.evaluate(async()=>{
        const url=document.querySelector('script[src*="/index-"]').src;
        const body=await (await fetch(url,{cache:"no-store"})).arrayBuffer();
        return {size:body.byteLength,hash:Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256",body))).join()};
      });
      const stats=await phone.evaluate(()=>window.stats);
      console.log("RTC bundle",js.size,stats);
      assert(js.size>=580000 && stats.rx>js.size && stats.max<16384);
      assert.equal(js.hash,Array.from(require("node:crypto").createHash("sha256").update(readFileSync(config.bundle)).digest()).join());
    }
    if(process.env.FF_RTC_TERM_TEST){
      const verified=await input.evaluate(async(_,{id,view})=>new Promise((resolve,reject)=>{
        const {port1,port2}=new MessageChannel();
        const timer=setTimeout(()=>reject(new Error("missing terminal frame")),12000);
        let large=false;
        port1.onmessage=({data:m})=>{
          if(m.type==="error")reject(new Error("socket error"));
          if(m.type!=="socket-data" || !m.binary)return;
          const d=new DataView(m.data.buffer,m.data.byteOffset,m.data.byteLength);
          const n=d.getBigInt64(0,true);
          if(n===123456789n)large=m.data.length===54008 && m.data.subarray(8).every((b,i)=>b===i%251);
          if(n===123456790n){
            clearTimeout(timer);
            port1.postMessage({type:"cancel"});
            resolve(large && m.data.subarray(8).join()==="23,24,25");
          }
        };
        parent.postMessage({type:"portal-socket",path:"/api/windows/"+id+"/terminal?page="+view},location.origin,[port2]);
      }),{id:config.terminalId,view:await (await phoneView).json()});
      assert(verified);
      const stats=await phone.evaluate(()=>window.stats);
      assert(stats.max<16384);
      console.log("PASS synthetic terminal 54008 bytes + next frame",stats);
      return;
    }
    if(process.env.FF_RTC_IDLE){
      await input.fill("idle draft");
      const count=await phone.evaluate(()=>window.closes?.length||0);
      await phone.waitForTimeout(48000);
      const losses=await phone.evaluate(n=>window.closes?.slice(n)||[],count);
      console.log("RTC idle 48s, WSS closes [code,ms]",losses);
      assert.deepEqual(losses,[]);
      assert.equal(await input.inputValue(),"idle draft");
      assert.equal(await input.evaluate(()=>fetch("/api/state").then(r=>r.status)),200);
      if(process.env.FF_RTC_IDLE==="only")return;
    }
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
    await input.fill("unsent draft");
    await phone.evaluate(()=>window.disconnectPortal());
    await phone.locator("#result[data-reason=wss_closed]").waitFor({state:"visible"});
    await phone.locator("#gate").waitFor({state:"hidden"});
    await openWorkbench(phone);
    assert.equal(await input.inputValue(),"unsent draft");
    assert.equal(await input.evaluate(async(_,id)=>{
      const posts=await (await fetch("/api/topics/"+id+"/chat")).json();
      return posts.filter(post=>post.text==="worker-synthetic").length;
    },topic),1);
    console.log("PASS Worker /portal/app, inline PNG, exact attachment bytes, reconnect without replay");
    await stopPortalWorker(phone,origin);
    assert.equal(await phoneApp.locator("#topic-shell").evaluate(()=>fetch("/api/state").then(response=>response.status)),200);
    const beforeUpload=await phone.evaluate(()=>window.stats);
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
    if(process.env.FF_RTC_PROBE){
      const stats=await phone.evaluate(()=>window.stats);
      console.log("RTC upload 75000",stats);
      assert(stats.max<16384 && stats.tx-beforeUpload.tx>75000 && stats.rx-beforeUpload.rx>75000);
    }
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
