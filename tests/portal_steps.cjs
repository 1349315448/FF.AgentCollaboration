// node tests/portal_steps.cjs <evidence-dir> with Playwright and CHROME_PATH
const {chromium}=require("playwright");
const assert=require("node:assert/strict");
const path=require("node:path");
const out=process.argv[2];
const assets=path.resolve(__dirname,"../src/FF.AgentCollaboration.Signaling/PortalAssets");
const csp="default-src 'self'; connect-src 'self' wss:; frame-ancestors 'self'; object-src 'none'; base-uri 'none'; form-action 'none'";

async function waitForFallback(page,timeout){
  const deadline=Date.now()+timeout;
  while(await page.evaluate(()=>choices.length<2)){
    assert.ok(Date.now()<deadline,"未在规定时间内回落");
    await page.waitForTimeout(50);
  }
}

function mockHost(mode) {
  if(window!==top)return;
  window.steps=[];window.choices=[];
  const encoder=new TextEncoder();
  Object.defineProperty(navigator,"serviceWorker",{value:mode==="missing"?undefined:{
    addEventListener(type,fn){if(type==="message")window.fromWorker=fn;},
    async register(path,{scope}){
      if(mode==="blocked")throw new Error("registration denied");
      if(path!=="/portal/worker.js" || scope!=="/portal")throw new Error("wrong scope");
      return {active:{postMessage(data,[port]){
        if(data.type==="portal-tab" && data.tab){window.workerTab=data.tab;port.postMessage(true);}
      }}};
    }
  }});
  document.addEventListener("DOMContentLoaded",()=>{
    const label=document.querySelector("#loading .portal-spinner + span");
    new MutationObserver(()=>steps.push(label.textContent)).observe(label,{childList:true});
  });
  window.WebSocket=class {
    static OPEN=1;
    readyState=1;
    count=0;
    replies=0;
    async encrypt(message){
      const iv=new Uint8Array(12);
      new DataView(iv.buffer).setBigUint64(4,BigInt(++this.replies));
      return crypto.subtle.encrypt({name:"AES-GCM",iv},this.key,encoder.encode(JSON.stringify(message)));
    }
    constructor(){window.ws=this;window.connected=true;setTimeout(()=>this.onopen(),80);}
    close(){this.readyState=3;this.onclose({code:1006,reason:"unsafe token=private"});}
    async send(data){
      const salt=new Uint8Array(64);
      if(!this.key){
        salt.set(data);
        const key=await crypto.subtle.importKey("raw",new Uint8Array(32),"HKDF",false,["deriveKey"]);
        this.key=await crypto.subtle.deriveKey({name:"HKDF",hash:"SHA-256",salt,
          info:encoder.encode("ff-portal-v1/"+"0".repeat(32)+"/host")},key,{name:"AES-GCM",length:256},false,["encrypt"]);
        this.guest=await crypto.subtle.deriveKey({name:"HKDF",hash:"SHA-256",salt,
          info:encoder.encode("ff-portal-v1/"+"0".repeat(32)+"/guest")},key,{name:"AES-GCM",length:256},false,["decrypt"]);
        this.onmessage({data:salt.slice(32).buffer});
        return;
      }
      const iv=new Uint8Array(12);
      new DataView(iv.buffer).setBigUint64(4,BigInt(++this.count));
      const request=JSON.parse(new TextDecoder().decode(await crypto.subtle.decrypt({name:"AES-GCM",iv},this.guest,data)));
      if(request.type==="request" && request.path==="/assets/fixture.js"){
        for(const frame of [{type:"response",status:200,staticBytes:8192},{type:"data",data:btoa("x".repeat(4096))}]){
          const packet=await this.encrypt({...frame,id:request.id});
          if(choices.at(-1)[0]){
            const part=new Uint8Array(packet.byteLength+1);
            part.set(new Uint8Array(packet),1);
            channel.onmessage({data:part.buffer});
          }else this.onmessage({data:packet});
        }
        return;
      }
      if(request.type==="transport" && !request.offer)choices.push([request.switch,request.reason]);
      const msg=request.type==="transport-ping"?{type:"transport-pong"}:this.count===1?{type:"connected",rtc:true,compact:true}:request.offer?
        {type:"transport-answer",sdp:"fixture"}:{type:"transport-ready",rtc:request.switch,
          diagnostic:{transport:request.switch?window.path:"encrypted-relay",reason:request.reason,extra:"secret.local 10.0.0.1 token=unsafe"}};
      const packet=await this.encrypt(msg);
      if(request.type==="transport-ping"){
        const part=new Uint8Array(packet.byteLength+1);
        part.set(new Uint8Array(packet),1);
        window.channel.onmessage({data:part.buffer});
        return;
      }
      setTimeout(()=>this.onmessage({data:packet}),request.offer && window.path==="turn-relay"?5300:100);
    }
  };
  window.RTCPeerConnection=class extends EventTarget {
    iceGatheringState="complete";
    createDataChannel(){window.peer=this;return window.channel={bufferedAmount:window.path==="stuck"?300000:256*1024,send(data){
      if(window.path==="silent")return;
      if(window.path==="throws")throw new Error("send failed");
      void window.ws.send(data.slice(1));
    },readyState:window.path==="late"?"connecting":"open"};}
    async createOffer(){return {sdp:window.path==="empty"?"v=0":"a=candidate:1 1 udp 1 secret.local 123 typ host"};}
    async setLocalDescription(d){this.localDescription=d;}
    async setRemoteDescription(){}
    close(){}
  };
}
(async()=>{
  const failures=[];
  const browser=await chromium.launch({executablePath:process.env.CHROME_PATH});
  try{
    for(const mode of ["missing","blocked"]){
      const page=await browser.newPage();
      await page.addInitScript(mockHost,mode);
      await page.route("**/*",route=>{
        const url=new URL(route.request().url());
        if(url.origin!=="https://fixture.invalid")return route.abort();
        const file=url.pathname==="/portal"?"index.html":path.basename(url.pathname);
        return route.fulfill({path:path.join(assets,file),headers:{"Content-Security-Policy":csp}});
      });
      await page.goto("https://fixture.invalid/portal");
      await page.fill("#code","0".repeat(32)+"."+"0".repeat(64));
      await page.locator("#pair button").click();
      await page.locator("#result").filter({hasText:"系统浏览器"}).waitFor({timeout:6000});
      assert.equal(await page.locator("iframe").count(),0);
      assert.equal(await page.evaluate(()=>!!window.connected),mode==="blocked");
      console.log(mode,await page.locator("#result").innerText());
      await page.screenshot({path:path.join(out,mode+".png")});
      await page.close();
    }
    for(const [width,theme] of [[390,"dark"],[390,"light"],[1440,"dark"],[1440,"light"]]){
      const page=await browser.newPage({viewport:{width,height:844},hasTouch:true,colorScheme:theme});
      page.setDefaultTimeout(9000);
      await page.addInitScript(mockHost,"normal");
      await page.route("**/*",route=>{
        const url=new URL(route.request().url());
        if(url.origin!=="https://fixture.invalid")return route.abort();
        if(url.pathname==="/portal/app")return route.fulfill({contentType:"text/html",body:"<div></div>"});
        const file=url.pathname==="/portal"?"index.html":path.basename(url.pathname);
        return route.fulfill({path:path.join(assets,file),headers:{"Content-Security-Policy":csp}});
      });
      await page.goto("https://fixture.invalid/portal");
      await page.evaluate(()=>window.path="direct-lan");
      await page.fill("#code","0".repeat(32)+"."+"0".repeat(64));
      await page.locator("#pair button").click();
      for(const [i,label] of ["中继连接"," WebRTC","中继连接"].entries()){
        const button=page.getByRole("button",{name:"切换为"+label});
        await button.waitFor();
        assert.equal(await page.locator("#loading button").count(),0);
        assert((await button.boundingBox()).y<(await page.locator("footer a").boundingBox()).y);
        await page.screenshot({path:path.join(out,width+"-"+theme+"-"+i+".png")});
        if(i<2)await button.tap();
      }
      assert.deepEqual(await page.evaluate(()=>choices.map(c=>c[0])),[true,false,true]);
      console.log("PASS negotiated directions",width,theme);
      await page.close();
    }
    for(const [routeKind,label] of [["silent",""],["stuck",""],["throws",""],["load-stall",""],["direct-lan","内网直连"],["direct-wan","WebRTC 公网直连"],["turn-relay","TURN 中继"],["empty","加密信令通道"],["late","加密信令通道"]]){
      const direct=routeKind!=="empty" && routeKind!=="late";
      const theme=routeKind==="silent"?"light":direct?"dark":"light";
      const expected="正在加载工作台…";
      const cause=routeKind==="direct-wan"?"数据通道持续拥塞":routeKind==="turn-relay"?"网络连通性检查失败":"数据通道断开";
      const relay="正在同步工作台…";
      const page=await browser.newPage({viewport:{width:390,height:844},colorScheme:theme,isMobile:true});
      const errors=[];
      page.on("pageerror",e=>errors.push(e.message));
      page.on("console",m=>{if(m.type()==="error")errors.push(m.text());});
      await page.addInitScript(mockHost);
      let releaseApp;
      const appGate=new Promise(resolve=>{releaseApp=resolve;});
      await page.route("**/*",async route=>{
        const url=new URL(route.request().url());
        if(url.origin!=="https://fixture.invalid")return route.abort();
        if(url.pathname==="/portal/app"){
          if(routeKind==="load-stall" && await page.evaluate(()=>choices.length===1))
            return route.fulfill({contentType:"text/html",body:"<div></div>"});
          await appGate;
          return route.fulfill({contentType:"text/html",body:'<div id="root"><div>工作台</div></div>'});
        }
        const file=url.pathname==="/portal"?"index.html":path.basename(url.pathname);
        await route.fulfill({path:path.join(assets,file),headers:{"Content-Security-Policy":csp}});
      });
      await page.goto("https://fixture.invalid/portal");
      const footer=page.locator("footer a");
      assert.equal(await footer.innerText(),"豫ICP备2026068282号");
      assert.equal(await footer.getAttribute("href"),"https://beian.miit.gov.cn/");
      assert.equal(await footer.getAttribute("rel"),"noopener noreferrer");
      assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth&&document.querySelector("footer").getBoundingClientRect().bottom<=innerHeight));
      const shot=name=>page.screenshot({path:path.join(out,routeKind+"-"+theme+"-"+name+".png")});
      await shot("gate");
      const submit=page.locator("#pair button");
      await page.fill("#code","invalid");
      await submit.click();
      await page.getByText("配对码格式不正确。").waitFor();
      assert.equal(await submit.innerText(),"重新连接");
      await shot("retry");
      await page.evaluate(v=>window.path=v,routeKind);
      await page.fill("#code","0".repeat(32)+"."+"0".repeat(64));
      const started=Date.now();
      await submit.click();
      const fault={silent:"dc_probe_timeout",stuck:"dc_probe_timeout",throws:"dc_send_error","load-stall":"dc_load_timeout"}[routeKind];
      if(fault){
        releaseApp();
        await waitForFallback(page,38000);
        await page.locator("#loading").waitFor({state:"hidden"});
        await page.frameLocator("iframe").locator("#root").waitFor();
        const elapsed=Date.now()-started;
        const decisions=await page.evaluate(()=>choices);
        const reason=decisions[1][1];
        assert.equal(reason,fault);
        assert.deepEqual(decisions,[[true,"ok"],[false,reason]]);
        console.log(routeKind,reason,elapsed,"ms");
        if(routeKind==="silent")assert(elapsed>=2500 && elapsed<6000);
        await page.evaluate(()=>ws.close());
        await page.locator("#relay").waitFor();
        await shot("relay");
        await page.locator("#relay").click();
        await page.locator("#loading").waitFor({state:"hidden"});
        assert.deepEqual(await page.evaluate(()=>choices[2]),[false,"relay_only"]);
        assert.deepEqual(errors,[]);
        await page.close();
        continue;
      }
      try {
        await page.locator("iframe").waitFor();
        assert.match(await page.locator("iframe").getAttribute("src"),/^\/portal\/app\?tab=/);
        const loading=page.locator("#loading");
        assert.ok(await loading.isVisible());
        assert.equal(await loading.locator(".portal-spinner + span").textContent(),expected);
        assert.equal(await page.locator("iframe").getAttribute("allow"),"microphone");
        assert.ok(await footer.isVisible());
        const meter=page.locator("#transfer progress");
        assert.ok(await meter.isVisible());
        assert.equal(await meter.getAttribute("value"),null);
        assert.equal(await page.locator("#transfer output").textContent(),"");
        await page.evaluate(()=>{
          const {port1,port2}=new MessageChannel();
          window.fromWorker({data:{type:"portal-fetch",tab:window.workerTab,method:"GET",path:"/assets/fixture.js"},ports:[port1]});
          port2.start();
        });
        await page.locator("#transfer output").filter({hasText:"50%"}).waitFor({timeout:3000});
        assert.equal(await meter.getAttribute("value"),"50");
        assert.equal(await loading.locator(".portal-spinner + span").textContent(),"正在下载工作台资源（当前文件）…");
        const colors=await loading.evaluate(el=>{
          const style=getComputedStyle(el);
          return [style.backgroundColor,style.color,getComputedStyle(document.querySelector("iframe")).backgroundColor];
        });
        const luminance=rgb=>rgb.match(/\d+/g).map(n=>Number(n)/255)
          .map(v=>v<=0.04045?v/12.92:((v+0.055)/1.055)**2.4)
          .reduce((sum,v,i)=>sum+v*[0.2126,0.7152,0.0722][i],0);
        const [bg,fg]=colors.map(luminance);
        const ratio=(Math.max(bg,fg)+0.05)/(Math.min(bg,fg)+0.05);
        console.log(theme,colors,"contrast",ratio.toFixed(2));
        if(ratio<4.5 || colors[0]!==colors[2] || (theme==="light")!==(bg>fg)) failures.push(theme+" loading contrast or iframe");
        await shot("loading");
      } finally { releaseApp(); }
      await page.locator("#loading").waitFor({state:"hidden"});
      assert.ok(!await footer.isVisible());
      if(routeKind==="late")await page.evaluate(()=>{channel.readyState="open";channel.onopen?.();});
      assert.deepEqual(await page.evaluate(()=>choices),[[direct,direct?"ok":routeKind==="empty"?"no_candidates":"channel_timeout"]]);
      if(direct){
        const start=Date.now();
        if(routeKind==="direct-wan"){
          await page.evaluate(()=>channel.bufferedAmount=256*1024+1);
          await page.frameLocator("iframe").locator("#root").evaluate(()=>{
            const m=new MessageChannel();
            parent.postMessage({type:"portal-socket",path:"/test"},location.origin,[m.port1]);
          });
        }else if(routeKind==="turn-relay"){
          await page.evaluate(()=>{peer.iceConnectionState="failed";peer.oniceconnectionstatechange();});
        }else await page.evaluate(()=>window.channel.onclose());
        await waitForFallback(page,16000);
        assert.match(await page.locator("#result").textContent(),new RegExp(cause));
        if(routeKind==="direct-lan")assert.equal(await page.locator("#result").getAttribute("data-reason"),"rtc_closed");
        if(routeKind==="direct-wan")assert(Date.now()-start>=10000);
        await page.locator("#loading").waitFor({state:"hidden"});
      }
      const steps=await page.evaluate(()=>window.steps);
      assert.doesNotMatch(steps.join(" "),/secret|10\.0\.0\.1|token|unsafe|candidate:/);
      assert.equal(await page.evaluate(()=>choices.length),direct?2:1);
      console.log(routeKind,steps);
      for(const step of ["正在连接信令服务器…","正在验证配对凭证…","正在建立 WebRTC 连接…",expected,
        ...(direct?[relay,"正在通过中继连接…"]:[])])assert.ok(steps.includes(step),step);
      const fallback="正在通过中继连接…";
      if(direct){
        const reconnect=steps.slice(steps.indexOf("正在通过中继连接…"));
        if(reconnect.length!==2 || reconnect[1]!==relay) failures.push("relay reconnect regressed");
      }else assert.ok(steps.includes(fallback));
      if(routeKind==="empty"){
        const draft=page.frameLocator("iframe").locator("#root > div");
        await draft.evaluate(e=>e.textContent="待发草稿");
        await page.evaluate(()=>ws.close());
        assert.equal(await page.locator("#result").innerText(),"远程连接已断开（信令连接关闭 1006），即将重连…");
        await page.locator("#gate").waitFor({state:"hidden",timeout:6000});
        await page.locator("#loading").waitFor({state:"hidden"});
        assert.equal(await draft.innerText(),"待发草稿");
        await page.evaluate(()=>ws.close());
        await page.waitForTimeout(1900);
        assert.equal(await page.locator("#result").innerText(),"远程连接已断开（信令连接关闭 1006）");
        assert.equal(await page.evaluate(()=>choices.length),2);
        console.log("PASS WSS 1006 once and draft");
      }
      assert.deepEqual(errors,[]);
      await page.close();
    }
    assert.deepEqual(failures,[]);
  }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1;});
