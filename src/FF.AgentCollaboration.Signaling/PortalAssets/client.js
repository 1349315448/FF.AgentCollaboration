const form = document.getElementById("pair");
const code = document.getElementById("code");
const name = document.getElementById("name");
const file = document.getElementById("file");
const result = document.getElementById("result");
const gate = document.getElementById("gate");
const loading = document.getElementById("loading");
function progress(text,showMeter=false) {
  document.getElementById("transfer").hidden=!showMeter;
  const label=loading.querySelector(".portal-spinner + span");
  if (label.textContent!==text) label.textContent=text;
}
const disconnects=new Map(Object.entries({
  wss_closed:"信令连接关闭",rtc_closed:"数据通道断开",ice_failed:"网络连通性检查失败",
  dc_backpressure:"数据通道持续拥塞",dc_send_error:"数据通道发送失败",
  dc_fragment_error:"数据分片异常",decrypt_error:"数据解密失败",bad_frame:"数据帧异常",
  dc_probe_timeout:"数据通道探测超时",dc_load_timeout:"直连加载超时"
}));
function disconnectText(reason,code) {
  const suffix=reason==="wss_closed" && Number.isInteger(code) ? " "+code : "";
  return "远程连接已断开（"+(disconnects.get(reason)??"连接中断")+suffix+"）";
}
let retryTimer;
const relayHint="正在通过中继连接…";
const relayButton=document.getElementById("relay");
const partSize=15*1024;
const forget = document.getElementById("forget");
const storageKey = "ff-portal-credential-v1";
const chunks = 32 * 1024;
const encoder = new TextEncoder();
const decoder = new TextDecoder();
const newTab=()=>hex(crypto.getRandomValues(new Uint8Array(16)));
let tab;
let worker;
try { worker=navigator.serviceWorker; } catch { /* Some WebViews deny access. */ }

async function checkCapabilities() {
  if (!window.isSecureContext || location.protocol!=="https:")
    throw new Error("请用证书受信任的 HTTPS 地址打开远程工作台。");
  if (!worker?.register || !worker.addEventListener)
    throw new Error("当前浏览器不支持安全后台代理（如微信内置浏览器），请点击右上角在系统浏览器（Safari / Chrome / Edge）中打开远程工作台。");
  if (!window.WebSocket || !window.MessageChannel || !window.ReadableStream || !window.AbortController ||
      !window.Request || !window.Response || !DataView.prototype.setBigUint64)
    throw new Error("当前浏览器缺少安全连接或流式传输能力，请在系统浏览器打开。");
  try {
    const bytes=crypto.getRandomValues(new Uint8Array(32));
    const key=await crypto.subtle.importKey("raw",bytes,"HKDF",false,["deriveKey"]);
    const aes=await crypto.subtle.deriveKey({name:"HKDF",hash:"SHA-256",salt:bytes,info:bytes},
      key,{name:"AES-GCM",length:256},false,["encrypt","decrypt"]);
    const spec={name:"AES-GCM",iv:nonce(0n)};
    await crypto.subtle.decrypt(spec,aes,await crypto.subtle.encrypt(spec,aes,bytes));
  } catch { throw new Error("当前浏览器不支持所需的 WebCrypto 加密，请在系统浏览器打开。"); }
  try { localStorage.setItem("ff-portal-check","1"); localStorage.removeItem("ff-portal-check"); }
  catch { throw new Error("无法保存设备凭据，请允许此网站使用本地存储后再配对。"); }
}
let active, iframe, frameCredential, savedCredential;
let opening = false;

function reserveBrowserConnection() {
  if (!navigator.locks) return Promise.resolve(()=>{});
  return new Promise((resolve,reject)=>{
    void navigator.locks.request("ff-workbench-portal",{ifAvailable:true},lock=>{
      if (!lock) { reject(new Error("此浏览器已有工作台连接，请返回原标签页。")); return; }
      return new Promise(release=>resolve(release));
    }).catch(reject);
  });
}

function fromHex(text) { return Uint8Array.from(text.match(/../g), value=>parseInt(value,16)); }
function hex(bytes) { return Array.from(bytes,value=>value.toString(16).padStart(2,"0")).join("").toUpperCase(); }
function base64(bytes) {
  let binary = "";
  for (let offset=0;offset<bytes.length;offset+=8192)
    binary += String.fromCharCode(...bytes.subarray(offset,offset+8192));
  return btoa(binary);
}
function fromBase64(text) { return Uint8Array.from(atob(text),value=>value.charCodeAt(0)); }
function nonce(counter) { const iv=new Uint8Array(12); new DataView(iv.buffer).setBigUint64(4,counter); return iv; }

class Tunnel {
  constructor(socket, secret, room, relayOnly=false) {
    this.relayOnly=relayOnly;
    this.socket=socket;
    this.secret=secret;
    this.room=room;
    this.peer=crypto.getRandomValues(new Uint8Array(32));
    this.readCounter=0n;
    this.writeCounter=0n;
    this.seq=0;
    this.entries=new Map();
    this.waiting=new Map();
    this.incoming=Promise.resolve();
    this.outgoing=Promise.resolve();
    this.closed=new AbortController();
    socket.binaryType="arraybuffer";
    socket.onopen=()=>socket.send(this.peer);
    socket.onmessage=event=>this.onPacket(event);
    socket.onclose=event=>{
      const reason=this.rtcReason??this.failure??"wss_closed";
      const message=disconnectText(reason,event?.code);
      this.disconnectMessage=message;
      this.closed.abort();
      this.accept?.(false);
      this.rtcPeer?.close();
      for(const finish of this.waiting.values())finish(null);
      for (const deliver of this.entries.values()) deliver({type:"error"});
      this.entries.clear();
      if (active===this) {
        active=null;
        if (iframe) iframe.hidden=true;
        gate.hidden=false;
        result.textContent=message;
        result.setAttribute?.("data-reason",reason);
        form.querySelector("button").disabled=false;
        form.querySelector("button").textContent="重新连接";
        if (this.ready && !opening && this.rtcLost && frameCredential) {
          // 新握手使用独立的加密帧序号。不可将旧 RTC 通道的半截数据直接换到信令套接字。
          void open(frameCredential,true,this.releaseBrowser,this.rtcReason);
        } else if (!opening) {
          this.releaseBrowser?.();
          if(this.ready && frameCredential && !this.retried && reason==="wss_closed") {
            result.textContent=message+"，即将重连…";
            retryTimer=setTimeout(()=>void open(frameCredential,this.relayOnly,undefined,undefined,true),1200);
          }
        }
      }
    };
  }

  onPacket({data}) {
    this.incoming=this.incoming.then(()=>this.receive(data)).catch(()=>{
      if(this.socket.readyState!==WebSocket.OPEN) return;
      this.failure??="bad_frame";
      if(this.rtcChannel) this.loseRtc(this.failure);
      else this.socket.close();
    });
  }

  async receive(data) {
    if (!this.decrypt) {
      if(data.byteLength!==32) throw new Error("握手无效");
      const salt=new Uint8Array(64);
      salt.set(this.peer); salt.set(new Uint8Array(data),32);
      const key=await crypto.subtle.importKey("raw",this.secret,"HKDF",false,["deriveKey"]);
      const derive=(side,usage)=>crypto.subtle.deriveKey({name:"HKDF",hash:"SHA-256",salt,
        info:encoder.encode(`ff-portal-v1/${this.room}/${side}`)},key,{name:"AES-GCM",length:256},false,[usage]);
      [this.decrypt,this.encrypt]=await Promise.all([derive("host","decrypt"),derive("guest","encrypt")]);
      if (this.closed.signal.aborted || this.socket.readyState!==WebSocket.OPEN) return;
      if (!this.relayOnly) progress("正在验证配对凭证…");
      await this.send({type:"connect",name:name.value.trim(),kind:matchMedia("(max-width: 767px)").matches?"phone":"computer"});
      return;
    }
    if(!data || data.byteLength<=16 || data.byteLength>chunks*3)throw new Error("数据帧异常");
    const plaintext=await crypto.subtle.decrypt({name:"AES-GCM",iv:nonce(++this.readCounter)},this.decrypt,data)
      .catch(error=>{this.failure="decrypt_error";throw error;});
    const message=JSON.parse(decoder.decode(plaintext));
    if (message.type==="connected") { this.accept?.(message); return; }
    if(message.type.startsWith("transport-")) { this.waiting.get(message.type)?.(message); return; }
    this.entries.get(message.id)?.(message);
    if (message.type==="end" || message.type==="error") this.entries.delete(message.id);
  }

  loseRtc(reason) {
    if (this.rtcLost) return;
    this.rtcLost=true;
    this.rtcReason=reason;
    this.socket.close();
  }

  // Ordered SCTP fragments are joined before authentication, one nonce per logical packet.
  receivePart(data) {
    const part=new Uint8Array(data);
    const offset=this.partial?.length??0;
    if (part.length<2 || part.length>partSize+1 || part[0]>1 ||
        (part[0]===1 && part.length!==partSize+1) || offset+part.length-1>chunks*3) {
      this.loseRtc("dc_fragment_error");
      return;
    }
    const bytes=new Uint8Array(offset+part.length-1);
    if (offset) bytes.set(this.partial);
    bytes.set(part.subarray(1),offset);
    this.partial=part[0]?bytes:null;
    if (!this.partial) this.onPacket({data:bytes});
  }

  send(message) {
    const task=this.outgoing.then(async()=>{
      const channel=this.rtcChannel ?? this.socket;
      const bytes=encoder.encode(JSON.stringify(message));
      if (bytes.length+16>chunks*3 || this.rtcLost || this.socket.readyState!==WebSocket.OPEN)
        throw new Error("连接不可用");
      const packet=new Uint8Array(await crypto.subtle.encrypt({name:"AES-GCM",iv:nonce(++this.writeCounter)},this.encrypt,bytes));
      const size=this.rtcChannel?partSize:packet.length;
      for(let i=0;i<packet.length;i+=size) {
        const deadline=performance.now()+10000;
        while(channel.bufferedAmount>256*1024 && this.socket.readyState===WebSocket.OPEN) {
          if(this.rtcChannel && channel.readyState!=="open")throw new Error("数据通道已断开");
          if(this.rtcChannel && performance.now()>=deadline) {
            this.loseRtc("dc_backpressure");
            throw new Error("数据通道拥塞");
          }
          await new Promise(resolve=>setTimeout(resolve,12));
        }
        if(this.socket.readyState!==WebSocket.OPEN || this.rtcLost) throw new Error("连接已断开");
        if(!this.rtcChannel) channel.send(packet);
        else {
          if(channel.readyState!=="open") throw new Error("数据通道已断开");
          const body=packet.subarray(i,i+size);
          const part=new Uint8Array(body.length+1);
          part[0]=Number(i+size<packet.length);
          part.set(body,1);
          channel.send(part.buffer);
        }
      }
    });
    // Never reuse a failed nonce sequence or move queued writes to the new tunnel.
    this.outgoing=task.catch(()=>{
      if(this.socket.readyState!==WebSocket.OPEN)return;
      if(this.rtcChannel) this.loseRtc("dc_send_error");
      else this.socket.close();
    });
    return task;
  }

  async probe() {
    const pong=this.waitFor("transport-pong",2500);
    void this.send({type:"transport-ping"}).catch(()=>this.waiting.get("transport-pong")?.(null));
    if(!await pong) {
      this.loseRtc("dc_probe_timeout");
      throw new Error("数据通道探测失败");
    }
  }

  waitFor(type,ms) {
    return new Promise(resolve=>{
      const finish=value=>{clearTimeout(timer);this.waiting.delete(type);resolve(value);};
      const timer=setTimeout(()=>finish(null),ms);
      this.waiting.set(type,finish);
    });
  }

  async negotiate(iceServers,relayOnly,fallbackReason) {
    const ready=this.waitFor("transport-ready",22000);
    if (relayOnly || !globalThis.RTCPeerConnection) {
      if (!relayOnly) progress(relayHint);
      await this.send({type:"transport",switch:false,reason:relayOnly?(fallbackReason||"relay_only"):"unsupported_rtc"});
      const selected=await ready;
      this.diagnostic=selected?.diagnostic;
      if (!selected) throw new Error("加密中继未就绪，请重新连接。");
      return;
    }
    let peer,channel,opened=false,reason="ice_failed",decided=false;
    ready.then(()=>{decided=true;});
    try {
      progress("正在建立 WebRTC 连接…");
      peer=new RTCPeerConnection({iceServers});
      channel=peer.createDataChannel("ff-portal-v1",{ordered:true});
      channel.binaryType="arraybuffer";
      channel.onmessage=event=>{if (this.rtcChannel===channel) this.receivePart(event.data);};
      // Bound browser SDP calls by the same transport deadline as the handshake.
      const untilReady=operation=>Promise.race([operation,ready.then(()=>{throw new Error("协商已结束");})]);
      const offer=await untilReady(peer.createOffer());
      await untilReady(peer.setLocalDescription(offer));
      const complete=await new Promise(resolve=>{
        const finish=()=>{clearTimeout(timer);peer.removeEventListener("icegatheringstatechange",changed);resolve(peer.iceGatheringState==="complete");};
        const changed=()=>{if(peer.iceGatheringState==="complete")finish();};
        const timer=setTimeout(finish,2000);
        peer.addEventListener("icegatheringstatechange",changed);
        changed();
      });
      const sdp=peer.localDescription.sdp;
      if(!/^a=candidate:/m.test(sdp)) reason=complete?"no_candidates":"gather_timeout";
      else {
        const answer=this.waitFor("transport-answer",8000);
        await this.send({type:"transport",compact:true,offer:sdp});
        const response=await Promise.race([answer,ready.then(()=>null)]);
        if(!response?.sdp) reason=response?"no_candidates":"answer_timeout";
        else {
          await untilReady(peer.setRemoteDescription({type:"answer",sdp:response.sdp}));
          reason=await new Promise(resolve=>{
            let settled=false;
            const finish=value=>{
              if(settled)return;
              settled=true;
              clearTimeout(timer);
              channel.onopen=channel.onclose=peer.oniceconnectionstatechange=null;
              resolve(value);
            };
            const timer=setTimeout(()=>finish("channel_timeout"),10000);
            channel.onopen=()=>finish("ok");
            channel.onclose=()=>finish("ice_failed");
            peer.oniceconnectionstatechange=()=>{if(peer.iceConnectionState==="failed")finish("ice_failed");};
            if(channel.readyState==="open") finish("ok");
            else if(channel.readyState==="closed" || peer.iceConnectionState==="failed") finish("ice_failed");
            ready.then(()=>finish("channel_timeout"));
          });
          opened=reason==="ok" && channel.readyState==="open";
        }
      }
    } catch { reason="ice_failed"; }
    if (!opened) progress(relayHint);
    let selected;
    try {
      if(!decided) await this.send({type:"transport",switch:opened,reason});
      selected=await ready;
      if (!selected) throw new Error("传输协商超时，请重新连接。");
    } catch (error) {
      peer?.close();
      throw error;
    }
    this.diagnostic=selected.diagnostic;
    if(selected.rtc && (!opened || channel.readyState!=="open")){
      peer?.close();
      this.socket.close();
      throw new Error("数据通道已断开，请重新连接。");
    }
    if(selected.rtc) {
      this.rtcPeer=peer;
      this.rtcChannel=channel;
      channel.onclose=()=>{
        if (this.socket.readyState!==WebSocket.OPEN) return;
        this.loseRtc("rtc_closed");
      };
      peer.oniceconnectionstatechange=()=>{
        if(this.socket.readyState===WebSocket.OPEN && peer.iceConnectionState==="failed")
          this.loseRtc("ice_failed");
      };
    } else {
      progress(relayHint);
      if(channel) channel.onmessage=null;
      peer?.close();
    }
  }

  route(data,port,socket) {
    const id=++this.seq;
    // Bind progress to this encrypted connection and request, never to a reusable tab ID.
    const track=!socket && this.onLoadRequest?.(data);
    const end=()=>{ this.entries.delete(id); port.close(); };
    this.entries.set(id,message=>{
      if (message.data) {
        message.data=fromBase64(message.data);
        if(socket && !message.binary) message.data=decoder.decode(message.data);
      }
      if(track) track(message);
      port.postMessage(message);
      if (message.type==="end" || message.type==="error") end();
    });
    port.onmessage=({data:message})=>{
      if(message.type==="cancel") { void this.send({type:"cancel",id}).catch(()=>{}); end(); }
      else if(!socket && message.type==="upload") {
        const bytes=message.data;
        if(!(bytes instanceof Uint8Array) || bytes.length>chunks) { this.entries.get(id)?.({type:"error"}); return; }
        void this.send({type:"data",id,data:base64(bytes)}).then(()=>port.postMessage({type:"upload-ack"}))
          .catch(()=>this.entries.get(id)?.({type:"error"}));
      } else if(!socket && message.type==="upload-end") {
        void this.send({type:"end",id}).catch(()=>this.entries.get(id)?.({type:"error"}));
      }
      else if(socket && message.type==="data") {
        const bytes=message.binary?new Uint8Array(message.data):encoder.encode(message.data);
        if (bytes.length>chunks) { this.entries.get(id)?.({type:"error"}); return; }
        void this.send({type:"data",id,binary:message.binary,data:base64(bytes)}).catch(()=>end());
      }
    };
    void this.send({type:socket?"socket":"request",id,path:data.path,method:data.method,headers:data.headers,body:!!data.body})
      .catch(()=>this.entries.get(id)?.({type:"error"}));
  }
}

async function connect(ticket,relayOnly=false,fallbackReason) {
  await checkCapabilities();
  let room,secret;
  if (/^[a-f\d]{32}\.[a-f\d]{64}$/i.test(ticket)) {
    const [id,key]=ticket.toLowerCase().split(".");
    room=id;
    secret=fromHex(key);
  } else {
    const pair=ticket.toUpperCase().replace(/[\s-]/g,"");
    if(!/^[0-9A-HJKMNP-TV-Z]{20}$/.test(pair))throw new Error("配对码格式不正确。");
    const digest=label=>crypto.subtle.digest("SHA-256",encoder.encode(`${label}/${pair}`));
    room=hex(new Uint8Array(await digest("ff-portal-room-v1")).subarray(0,16)).toLowerCase();
    secret=new Uint8Array(await digest("ff-portal-bind-v1"));
  }
  const mac=await crypto.subtle.importKey("raw",secret,{name:"HMAC",hash:"SHA-256"},false,["sign"]);
  const token=hex(new Uint8Array(await crypto.subtle.sign("HMAC",mac,encoder.encode("ff-portal-guest-v1"))));
  let reachedHost=false;
  for(let attempt=0;attempt<5;attempt++) {
    const address=new URL(`/api/portal/${room}/guest`,location.href);
    address.protocol="wss:";
    let socket;
    if (!relayOnly) progress("正在连接信令服务器…");
    try { socket=new WebSocket(address,["ff-portal-v1",token]); }
    catch { throw new Error("当前浏览器无法建立 WSS 连接，请在系统浏览器打开。"); }
    const tunnel=new Tunnel(socket,secret,room,relayOnly);
    const response=await new Promise(resolve=>{
      const deadline=setTimeout(()=>{ tunnel.accept(false); socket.close(); },6000);
      tunnel.accept=value=>{ clearTimeout(deadline); resolve(value); };
    });
    if (response?.credential) {
      socket.close();
      savedCredential=response.credential;
      localStorage.setItem(storageKey,savedCredential);
      return connect(response.credential,relayOnly,fallbackReason);
    }
    if (response) {
      tunnel.diagnostic=response.diagnostic;
      if(response.rtc) {
        tunnel.canRtc=!!response.compact && typeof globalThis.RTCPeerConnection==="function";
        try { await tunnel.negotiate(response.iceServers || [],relayOnly || !response.compact,fallbackReason); }
        catch (error) { socket.close(); throw error; }
      }
      return {tunnel,credential:ticket};
    }
    reachedHost ||= !!tunnel.decrypt;
    await new Promise(resolve=>setTimeout(resolve,1000));
  }
  throw new Error(reachedHost ? "主电脑未确认配对凭证，请检查配对码或重新配对。" :
    "未能通过信令连接主电脑，请检查网络、主电脑在线状态和配对码有效期。");
}

function showWorkbench(credential) {
  // Keep the same document and its in-memory File objects when the bound device reconnects.
  if (!iframe || frameCredential!==credential) {
    iframe?.remove();
    iframe=document.createElement("iframe");
    iframe.title="FF 工作台";
    iframe.allow="microphone";
    iframe.src=`/portal/app?tab=${encodeURIComponent(tab)}&upload=1`;
    iframe.referrerPolicy="no-referrer";
    document.body.append(iframe);
    frameCredential=credential;
  }
  iframe.hidden=false;
  gate.hidden=true;
  return iframe;
}

function bindPortalWorker(signal) {
  return new Promise((resolve,reject)=>{
    let installing, reply, finished=false;
    const deadline=setTimeout(()=>finish(new Error("浏览器初始化超时，请重新连接。")),30_000);
    const disconnect=()=>finish(new Error("远程连接已断开，可重新连接。"));
    function finish(error) {
      if (finished) return;
      finished=true;
      clearTimeout(deadline);
      signal.removeEventListener("abort",disconnect);
      installing?.removeEventListener("statechange",activated);
      reply?.close();
      if (error) reject(error);
      else resolve();
    }
    function bind(worker) {
      const {port1,port2}=new MessageChannel();
      reply=port1;
      port1.onmessage=()=>finish();
      try { worker.postMessage({type:"portal-tab",tab},[port2]); }
      catch (error) { port2.close(); finish(error); }
    }
    function activated() {
      if (installing.state==="activated") {
        installing.removeEventListener("statechange",activated);
        bind(installing);
      }
      if (installing.state==="redundant") finish(new Error("浏览器初始化失败，请重新连接。"));
    }
    if (signal.aborted) { disconnect(); return; }
    signal.addEventListener("abort",disconnect,{once:true});
    worker.register("/portal/worker.js",{scope:"/portal"}).then(registration=>{
      if (finished) return;
      if (registration.active) { bind(registration.active); return; }
      installing=registration.installing ?? registration.waiting;
      if (!installing) { finish(new Error("浏览器初始化失败，请重新连接。")); return; }
      installing.addEventListener("statechange",activated);
      activated();
    }).catch(finish);
  });
}

function waitForWorkbench(frame,tunnel,reused=false) {
  return new Promise((resolve,reject)=>{
    let observer;
    const signal=tunnel.closed.signal;
    const bar=document.getElementById("transfer");
    const meter=bar.querySelector("progress"),percent=bar.querySelector("output");
    const route=document.getElementById("switch-route");
    let deadline,finished=false,phase=reused?1:0,displayed;
    let lastStage="工作台入口",lastStatus=0,rank=0;
    const milestones=new Set();
    function advance(key){
      if(key && milestones.has(key))return;
      if(key)milestones.add(key);
      clearTimeout(deadline);
      deadline=setTimeout(stalled,30000);
    }
    function note(label,order,status=0){
      if(order<rank)return;
      if(lastStage!==label || status)lastStatus=status;
      lastStage=label;
      rank=order;
    }
    function draw(text,value){
      progress(text,true);
      if(value===undefined) meter.removeAttribute("value");
      else meter.value=value;
      percent.textContent=value===undefined?"":value+"%";
    }
    function sync(next){
      if(next<=phase)return;
      phase=next;
      draw(next===1?"正在同步工作台…":"正在同步群聊…");
    }
    draw(reused?"正在同步工作台…":"正在加载工作台…");
    // Only switch a negotiated route. Reuse the browser reservation and drafts,
    // never the old encrypted stream or its in-flight requests.
    const direct=!!tunnel.rtcChannel;
    if(direct || tunnel.canRtc){
      route.textContent=direct?"切换为中继连接":"切换为 WebRTC";
      route.hidden=false;
      route.onclick=()=>{
        if(finished||signal.aborted)return;
        tunnel.restartRequested=true;
        tunnel.restartRelay=direct;
        finish(new Error("正在切换连接…"));
      };
    }
    function stalled(){
      if(finished)return;
      if(tunnel.rtcChannel) tunnel.loseRtc("dc_load_timeout");
      const http=lastStatus ? "HTTP "+lastStatus : "未收到响应";
      finish(new Error("工作台加载超时（"+lastStage+" · "+http+"），请重新连接。若内置浏览器限制页面加载，请用系统浏览器打开。"));
    }
    const cap=setTimeout(stalled,180000);
    deadline=setTimeout(stalled,30000);
    tunnel.onLoadRequest=({method,path})=>{
      if(finished)return;
      const url=path.split("?")[0];
      const page=method==="POST" && url==="/api/page";
      const events=method==="GET" && url==="/api/events";
      if(!page && method!=="GET")return;
      const stage=url==="/api/state"?1:/^\/api\/topics\/[a-f0-9]{32}\/chat$/i.test(url)?2:0;
      const asset=url==="/" || url.startsWith("/assets/") || url.startsWith("/vendor/");
      if(!stage && !page && !events && (reused || !asset))return;
      const label=page?"页面登记":events?"事件订阅":stage===1?"同步工作台":stage===2?"同步群聊":
        url==="/"?"工作台入口":url.startsWith("/vendor/")?"基础资源":"工作台资源";
      const order=stage?stage+3:events?3:page?2:url==="/"?0:1;
      note(label,order);
      // Cached assets never enter this tunnel. Count each boot milestone only once.
      if(page || events)advance(label);
      sync(stage);
      let ok=false,size=0,total=0;
      const file={};
      return message=>{
        if(finished)return;
        if(message.type==="response"){
          const status=message.status;
          if(Number.isInteger(status) && status>=100 && status<=599)note(label,order,status);
          ok=status===200;
          if(ok && (page || events))advance(label+"-headers");
          if(status===304 && (stage || asset))advance(label+"-validated");
          // Only a single file's size is known. Never invent a total for the whole page.
          if(ok && asset && !phase && Number.isSafeInteger(message.staticBytes) && message.staticBytes>0){
            total=message.staticBytes;
            if(!displayed || displayed.total<total){
              displayed={file,total};
              draw("正在加载工作台…");
            }
          }
        }else if(ok && message.type==="data" && message.data?.byteLength>0){
          // An open event stream must not mask a stalled snapshot with heartbeats.
          advance(events || page ? label+"-first" : undefined);
          size+=message.data.byteLength;
          if(!phase && displayed?.file===file){
            const n=Math.floor(100*size/total);
            if(n>0 && size<=total)draw("正在下载工作台资源（当前文件）…",n);
            else draw("正在加载工作台…");
          }
        }else if(message.type==="end" || message.type==="error"){
          ok=false;
          if(displayed?.file===file){
            displayed=undefined;
            if(!phase)draw("正在加载工作台…");
          }
        }
      };
    };
    const disconnect=()=>finish(new Error("远程连接已断开，可重新连接。"));
    function finish(error) {
      if(finished)return;
      finished=true;
      clearTimeout(cap);
      route.hidden=true;
      route.onclick=null;
      tunnel.onLoadRequest=null;
      clearTimeout(deadline);
      observer?.disconnect();
      signal.removeEventListener("abort",disconnect);
      frame.removeEventListener("load",inspect);
      // A failed first navigation may have no document to resync. Keep established drafts.
      if (error && !reused && iframe===frame) {
        frame.remove();
        iframe=undefined;
        frameCredential=undefined;
      }
      if (error) reject(error);
      else resolve();
    }
    function inspect() {
      observer?.disconnect();
      const doc=frame.contentDocument;
      if (finished || !doc?.body) return;
      const stage=doc.body.dataset?.portalStage;
      if(stage==="state" || stage==="chat"){
        const next=stage==="state"?1:2;
        if(next>=phase){
          note(next===1?"同步工作台":"同步群聊",next+3);
          advance("dom-"+stage);
          sync(next);
        }
      }
      if (doc.getElementById("root")?.firstElementChild && !doc.body.hasAttribute("data-starting")) {
        finish();
        return;
      }
      observer=new MutationObserver(inspect);
      observer.observe(doc.body,{attributes:true,attributeFilter:["data-starting","data-portal-stage"],childList:true,subtree:true});
    }
    if (signal.aborted) { disconnect(); return; }
    signal.addEventListener("abort",disconnect,{once:true});
    frame.addEventListener("load",inspect);
    inspect();
  });
}

async function open(ticket,relayOnly=false,heldBrowser,fallbackReason,retried=false) {
  if(retryTimer)clearTimeout(retryTimer);
  if (active || opening) return;
  opening = true;
  const button=form.querySelector("button");
  button.disabled=true;
  gate.hidden=true;
  progress(relayOnly ? "正在通过中继连接…" : "正在连接信令服务器…");
  loading.hidden=false;
  let releaseBrowser,tunnel,credential,relayRetry;
  try {
    releaseBrowser=heldBrowser ?? await reserveBrowserConnection();
    ({tunnel,credential}=await connect(ticket,relayOnly,fallbackReason));
    if (iframe && frameCredential!==credential) {
      iframe.remove();
      iframe=undefined;
      frameCredential=undefined;
      tab=undefined;
    }
    active=tunnel;
    tunnel.releaseBrowser=releaseBrowser;
    tunnel.retried=retried;
    savedCredential=credential;
    if(location.search==="?pair=1")history.replaceState(null,"",location.pathname);
    localStorage.setItem(storageKey,credential);
    relayButton.hidden=forget.hidden=false;
    code.value="";
    code.required=false;
    code.placeholder="已绑定此浏览器";
    if (tunnel.rtcChannel) await tunnel.probe();
    if (!iframe) tab=newTab();
    try { await bindPortalWorker(tunnel.closed.signal); }
    catch(error) {
      if (tunnel.closed.signal.aborted) throw error;
      throw new Error("安全后台代理启动失败，请允许 Service Worker 后重新连接，或在系统浏览器（Safari / Chrome / Edge）中打开远程工作台。");
    }
    progress("正在加载工作台…");
    if (active!==tunnel) throw new Error("远程连接已断开，可重新连接。");
    const reused=!!iframe && frameCredential===credential;
    const frame=showWorkbench(credential);
    if (reused) frame.contentWindow.dispatchEvent(new Event("ff:portal-resync"));
    await waitForWorkbench(frame,tunnel,reused);
    tunnel.ready=true;
  } catch(error) {
    if (!relayOnly && tunnel?.rtcLost && !tunnel.restartRequested) relayRetry=credential;
    const priorDisconnect=tunnel?.disconnectMessage;
    const failed=active;
    active=null;
    failed?.socket.close();
    if (iframe) iframe.hidden=true;
    gate.hidden=false;
    button.textContent="重新连接";
    const detail=priorDisconnect ?? (/[一-鿿]/.test(error.message) ? error.message : "远程连接失败，请检查浏览器权限与网络后重新连接。");
    if(retried) result.textContent=result.textContent.replace("，即将重连…","")+"。"+(detail.startsWith("工作台加载超时")?detail:"重连失败，请手动重连。");
    else result.textContent=fallbackReason ? disconnectText(fallbackReason)+"。"+detail : detail;
  } finally {
    if (!active && !relayRetry && !tunnel?.restartRequested) releaseBrowser?.();
    loading.hidden=true;
    opening = false;
    button.disabled = false;
    if (tunnel?.restartRequested) void open(credential,tunnel.restartRelay,releaseBrowser);
    else if (relayRetry) void open(relayRetry,true,releaseBrowser,tunnel.rtcReason,retried);
    else openFromHash();
  }
}

worker?.addEventListener?.("message",event=>{
  const port = event.ports[0];
  if (!tab || !port || event.data?.tab !== tab) return;
  if (event.data.type === "portal-locate") {
    port.postMessage(!!active);
    port.close();
  } else if (event.data.type === "portal-fetch") {
    if(active) active.route(event.data,port,false);
    else port.postMessage({type:"error"});
  }
});
window.addEventListener("message",event=>{
  const port=event.ports[0];
  if(event.origin!==location.origin || event.source!==iframe?.contentWindow || !port) return;
  const data=event.data;
  if(data?.type==="portal-socket") {
    if(active) active.route(data,port,true);
    else port.postMessage({type:"error"});
  } else if(data?.type==="portal-attachment") {
    if(active && typeof data.path==="string" &&
      /^\/api\/(?:topics\/[a-f0-9]{32}\/chat|windows\/[a-f0-9]{32}\/messages)$/i.test(data.path))
      active.route({path:data.path,method:"POST",headers:data.headers,body:true},port,false);
    else port.postMessage({type:"error"});
  }
});

async function loadKey(key) {
  if (key.size>4096) throw new Error("钥匙文件格式无效。");
  const saved=JSON.parse(await key.text());
  if(saved.format!=="ffkey-v1" || new URL(saved.portal).origin!==location.origin) throw new Error("钥匙不属于当前信令服务。");
  code.value=saved.code;
}
file.addEventListener("change",()=>{ if(file.files[0]) void loadKey(file.files[0]).catch(error=>{result.textContent=error.message;}); });
gate.addEventListener("dragover",event=>event.preventDefault());
gate.addEventListener("drop",event=>{
  event.preventDefault();
  if(event.dataTransfer.files[0]) void loadKey(event.dataTransfer.files[0]).catch(error=>{result.textContent=error.message;});
});
form.addEventListener("submit",event=>{event.preventDefault(); void open(code.value.trim()||savedCredential||"");});
relayButton.addEventListener("click",()=>void open(code.value.trim()||savedCredential,true));
forget.addEventListener("click",()=>{
  if (localStorage.getItem(storageKey)===savedCredential) localStorage.removeItem(storageKey);
  location.replace(location.pathname+"?pair=1");
});
name.value=matchMedia("(max-width: 767px)").matches?"手机":"副电脑";
function openFromHash() {
  const fragment = location.hash.slice(1);
  if (opening || !fragment) return false;
  history.replaceState(null,"",location.pathname+location.search);
  if (!active) {
    code.value = fragment;
    void open(fragment);
  }
  return true;
}
window.addEventListener("hashchange",openFromHash);
if (!openFromHash()) {
  try { if(!new URLSearchParams(location.search).has("pair")) savedCredential=localStorage.getItem(storageKey); } catch { result.textContent="请允许本地存储后再配对。"; }
  if (savedCredential) {
    code.required=false;
    code.placeholder="已绑定，可直接重连";
    relayButton.hidden=forget.hidden=false;
    void open(savedCredential);
  }
}
