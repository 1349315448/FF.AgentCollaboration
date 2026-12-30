import { fact } from "../store/channel";
type Revision = {epoch:string;revision:number};
type Change = Revision & {from:number;scope:"state"|"chat"|"both";topic:string|null};
const stateChanged=fact<Change|null>();
const recoverDrafts=fact<Document>();
const retired=fact();
const locking=fact();
const locked=fact();
const unlocked=fact();
const resync=fact();

// Only this module can publish page lifecycle facts. Finish teardown before React unmounts.
export const onStateChange=stateChanged.subscribe;
export const onRecoverDrafts=recoverDrafts.subscribe;
export const onPageRetired=retired.subscribe;
export const beforePrivacyLock=locking.subscribe;
export const onPrivacyLocked=locked.subscribe;
export const onPrivacyUnlocked=unlocked.subscribe;
export const onPortalResync=resync.subscribe;

export let pageId = "";
export let pageRetired = false;
export const remoteWorkbench = typeof window !== "undefined" && window.location.pathname === "/portal/app" && window.parent !== window;
export const fullControlWorkbench = remoteWorkbench || (typeof window !== "undefined" && window.location.hostname === "127.0.0.1");

export function pageSocketUrl(address: string | URL) {
  const url = new URL(address);
  url.searchParams.set("page", pageId);
  return url;
}

export function openWorkbenchSocket(address:string|URL) {
  const url=pageSocketUrl(address);
  return remoteWorkbench ? new PortalSocket(url) : new WebSocket(url);
}

class PortalSocket extends EventTarget {
  readyState:number=WebSocket.CONNECTING;
  binaryType:BinaryType="arraybuffer";
  onopen:((event:Event)=>void)|null=null;
  onmessage:((event:MessageEvent)=>void)|null=null;
  onerror:((event:Event)=>void)|null=null;
  onclose:((event:CloseEvent)=>void)|null=null;
  private port:MessagePort;

  constructor(address:URL) {
    super();
    const {port1,port2}=new MessageChannel();
    this.port=port1;
    port1.onmessage=({data})=>{
      if(data.type==="open") {
        this.readyState=WebSocket.OPEN;
        const event=new Event("open");
        this.dispatchEvent(event);this.onopen?.(event);
      } else if(data.type==="socket-data") {
        const payload=data.binary ? data.data.buffer : data.data;
        const event=new MessageEvent("message",{data:payload});
        this.dispatchEvent(event);this.onmessage?.(event);
      } else if(data.type==="end" || data.type==="error") this.finish(data.type==="end");
    };
    window.parent.postMessage({type:"portal-socket",path:address.pathname+address.search},location.origin,[port2]);
  }

  send(data:string|ArrayBuffer|ArrayBufferView) {
    if(this.readyState!==WebSocket.OPEN)return;
    this.port.postMessage({type:"data",binary:typeof data!=="string",data});
  }

  close() {
    if(this.readyState>=WebSocket.CLOSING)return;
    this.port.postMessage({type:"cancel"});
    this.finish(true);
  }

  private finish(clean:boolean) {
    this.port.close();
    this.readyState=WebSocket.CLOSED;
    if(!clean) {
      const error=new Event("error");
      this.dispatchEvent(error);this.onerror?.(error);
    }
    const event=new CloseEvent("close",{wasClean:clean,code:clean?1000:1006});
    this.dispatchEvent(event);this.onclose?.(event);
  }
}

function retirePage() {
  if (pageRetired) return;
  pageRetired = true;
  const recovery = document.implementation.createHTMLDocument("工作台已在新页面打开");
  recoverDrafts.publish(recovery);
  retired.publish();
  if (recovery.body.childElementCount) {
    // 仅把尚未保存的文字留给用户复制，不将其写回项目或上传给宿主。
    const heading = recovery.createElement("h1");
    heading.textContent = "工作台已在新页面打开。请复制本页未保存的修改。";
    recovery.body.prepend(heading);
    recovery.documentElement.lang = "zh-CN";
    const html = new Blob(["<!doctype html>", recovery.documentElement.outerHTML], { type:"text/html;charset=utf-8" });
    location.replace(URL.createObjectURL(html));
    return;
  }
  window.close();
  if (!window.closed) location.replace("/page-inactive.html");
}

export function lockWorkbenchPage() {
  if(pageRetired)return;
  document.documentElement.inert = false;
  locking.publish();
  locked.publish();
}

export async function openWorkbenchPage(start: () => void) {
  const response = await fetch("/api/page", { method:"POST", headers:{"X-FF-Page":"open"}, cache:"no-store" });
  if(response.status===423){lockWorkbenchPage();return;}
  if (!response.ok) throw new Error("无法连接工作台，请刷新页面重试。");
  pageId = await response.json();
  const eventUrl = "/api/events?page=" + encodeURIComponent(pageId) + "&scoped=1";
  let cursor:Revision|undefined;
  function invalidate(data:string) {
    let change:Change|undefined;
    if(data!=="state") {
      try { change=JSON.parse(data); } catch { /* Legacy full refresh below. */ }
    }
    const delta=change && cursor && cursor.epoch===change.epoch &&
      change.from===cursor.revision && change.revision>cursor.revision ? change : null;
    cursor=change;
    if(started) stateChanged.publish(delta);
    else { started=true;start(); }
  }
  let started = false;
  let events: EventSource | undefined;
  let reconnectTimer: number | undefined;
  function stopListening() {
    window.clearTimeout(reconnectTimer);
    reconnectTimer = undefined;
    const source = events;
    events = undefined;
    source?.close();
  }
  function listen() {
    if (pageRetired) return;
    stopListening();
    const source = new EventSource(eventUrl);
    events = source;
    source.onmessage = event => {
      if (events !== source) return;
      if (event.data === "replaced") {
        stopListening();
        retirePage();
      } else if (event.data === "locked") {
        lockWorkbenchPage();
      } else if (event.data === "state" || event.data.startsWith("{")) {
        unlocked.publish();
        document.documentElement.inert = false;
        invalidate(event.data);
      }
    };
    source.onerror = () => {
      if (events !== source || pageRetired) return;
      const dot = document.getElementById("connection");
      if (dot) {
        dot.dataset.state = remoteWorkbench ? "connecting" : "offline";
        dot.title = "正在重新连接工作台";
        dot.setAttribute("aria-label", dot.title);
      } else if (!started) {
        document.getElementById("root")!.textContent = "正在重新连接工作台…";
      }
      // SW 停止可让浏览器永久关闭流。新建连接仍沿用原页面编号。
      if (source.readyState === EventSource.CLOSED) {
        stopListening();
        reconnectTimer = window.setTimeout(listen, 1000);
      }
    };
  }
  document.addEventListener("visibilitychange",async()=>{
    if(document.hidden || !cursor || !events || pageRetired)return;
    const source=events;
    try {
      const result=await fetch("/api/events/revision",{cache:"no-store"});
      if(!result.ok)throw new Error("无法核对修订号");
      const latest:Revision=await result.json();
      if(events===source && cursor && (latest.epoch!==cursor.epoch || latest.revision>cursor.revision)) listen();
    } catch {
      if(events===source && !document.hidden)listen();
    }
  });
  window.addEventListener("pagehide", stopListening);
  // The separately deployed Portal still sends this DOM event. Inbound only.
  if(remoteWorkbench){
    const reconnect=()=>{
      if(pageRetired)return;
      listen();
      resync.publish();
    };
    window.addEventListener("ff:portal-resync",reconnect);
    onPageRetired(()=>window.removeEventListener("ff:portal-resync",reconnect));
  }
  window.addEventListener("pageshow", event => {
    if (event.persisted && !pageRetired) {
      document.documentElement.inert = true;
      listen();
    }
  });
  listen();
  // Only local pages need the first lock decision. A remote snapshot may beat
  // the stream; invalidate(null) on its first revision closes that read gap.
  if(remoteWorkbench && !started && !pageRetired) {
    started=true;
    start();
  }
}
