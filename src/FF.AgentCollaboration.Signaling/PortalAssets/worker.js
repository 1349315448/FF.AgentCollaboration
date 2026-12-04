const tabs = new Map();
const clientsByTab = new Map();
const parentLookups = new Map();
self.addEventListener("install", event => event.waitUntil(self.skipWaiting()));
self.addEventListener("activate", event => event.waitUntil(self.clients.claim()));
self.addEventListener("message", event => {
  if (event.data?.type !== "portal-tab" || !isGate(event.source)) return;
  tabs.set(event.data.tab, event.source.id);
  event.ports[0]?.postMessage(true);
});

self.addEventListener("fetch", event => {
  const url = new URL(event.request.url);
  if (url.origin !== self.location.origin) return;
  const app = url.pathname === "/portal/app";
  // 浏览器直接加载入口和公共资源，工作台请求才交给远端隧道。
  if (!app && (url.pathname === "/portal" || url.pathname.startsWith("/portal/") || !event.clientId)) return;
  event.respondWith(routeFetch(event,url));
});

async function routeFetch(event,url) {
  if (url.pathname === "/portal/app" && event.request.mode === "navigate") {
    const tab = url.searchParams.get("tab");
    const parent = tab && await findParent(tab);
    if (parent) {
      clientsByTab.set(event.resultingClientId, tab);
      return proxy(event.request, parent, tab, "/");
    }
    return new Response(null,{status:401});
  }

  let tab = clientsByTab.get(event.clientId);
  if (!tab && event.clientId) {
    const client = await self.clients.get(event.clientId);
    const page = client && new URL(client.url);
    if (page?.pathname === "/portal/app") {
      tab = page.searchParams.get("tab");
      if (!tab) return new Response(null,{status:401});
      clientsByTab.set(event.clientId,tab);
    }
  }
  if (!tab) return fetch(event.request);
  const parent = await findParent(tab);
  if (!parent) return new Response(null,{status:401});
  return proxy(event.request,parent,tab,url.pathname+url.search);
}

function isGate(client) {
  if (!client?.id || !client.url) return false;
  const url = new URL(client.url);
  return url.origin === self.location.origin && url.pathname === "/portal";
}

async function findParent(tab) {
  const id = tabs.get(tab);
  const known = id && await self.clients.get(id);
  if (isGate(known)) return known;
  tabs.delete(tab);
  if (!parentLookups.has(tab)) {
    const lookup = locateParent(tab).finally(()=>parentLookups.delete(tab));
    parentLookups.set(tab,lookup);
  }
  return parentLookups.get(tab);
}

async function locateParent(tab) {
  const candidates = (await self.clients.matchAll({type:"window",includeUncontrolled:true})).filter(isGate);
  if (!candidates.length) return null;
  // Worker 重启后，由持有该 tab 的父页认领。探测只发送 tab，确认前不转发工作台请求。
  return new Promise(resolve=>{
    const probes = [];
    const deadline = setTimeout(()=>finish(null),2000);
    function finish(parent) {
      clearTimeout(deadline);
      for (const port of probes) port.close();
      if (parent) tabs.set(tab,parent.id);
      resolve(parent);
    }
    for (const parent of candidates) {
      const {port1,port2} = new MessageChannel();
      probes.push(port1);
      port1.onmessage = ({data})=>{if(data === true) finish(parent);};
      parent.postMessage({type:"portal-locate",tab},[port2]);
    }
  });
}

async function nextChunk(reader) {
  while (true) {
    const {done,value}=await reader.read();
    if (done) return undefined;
    if (value.length) return value;
  }
}

function needsBoundary(headers) {
  const type=headers["content-type"];
  return !type || /^multipart\/form-data(?:\s*;|$)/i.test(type) && !/;\s*boundary\s*=/i.test(type);
}

function restoreBoundary(headers, prefix) {
  const text=new TextDecoder().decode(prefix);
  const end=text.indexOf("\r\n\r\n");
  const partHeaders=end<0 ? text : text.slice(0,end);
  const boundary=/^--([A-Za-z0-9_-]{1,70})\r\n/.exec(partHeaders)?.[1];
  if (boundary && /\r\nContent-Disposition:[ \t]*form-data\b/i.test(partHeaders))
    headers["content-type"]="multipart/form-data; boundary="+boundary;
}

async function proxy(request, parent, tab, path) {
  const canUpload=request.method!=="GET" && request.method!=="HEAD";
  const reader=canUpload ? request.body?.getReader() : null;
  const headers=Object.fromEntries(request.headers);
  const initial=[];
  try {
    // Workers without an exposed body stream can still read the serialized request.
    const first=reader ? await nextChunk(reader) : canUpload ? new Uint8Array(await request.arrayBuffer()) : undefined;
    if (first?.length) initial.push(first);
    if (initial.length && needsBoundary(headers)) {
      // A stream can split the first part's headers between chunks.
      const prefix=new Uint8Array(8192);
      let length=0;
      for (let chunk=first;chunk;) {
        const slice=chunk.subarray(0,prefix.length-length);
        prefix.set(slice,length);
        length+=slice.length;
        if (!reader || length===prefix.length || !prefix.subarray(0,Math.min(length,2)).every(byte=>byte===45) ||
            new TextDecoder().decode(prefix.subarray(0,length)).includes("\r\n\r\n")) break;
        chunk=await nextChunk(reader);
        if (chunk) initial.push(chunk);
      }
      restoreBoundary(headers,prefix.subarray(0,length));
    }
  } catch {
    void reader?.cancel().catch(()=>{});
    return new Response(null,{status:502});
  }
  const {port1, port2} = new MessageChannel();
  let listener;
  let uploadDone;
  let responded = false, stopped = false, streamOpen = true;
  const response = new Promise(resolve => { listener = resolve; });
  let controller;
  const body = new ReadableStream({
    start(stream) { controller = stream; },
    cancel() { streamOpen = false; stop(); }
  });
  const timeout = setTimeout(() => {
    respond(new Response(null,{status:504}));
    stop();
  },initial.length ? 600_000 : 30_000);
  port1.onmessage = ({data}) => {
    if (stopped) return;
    if(data.type === "upload-ack") {
      const acknowledge = uploadDone;
      uploadDone = undefined;
      acknowledge?.(true);
    } else if (data.type === "response" && !responded) {
      clearTimeout(timeout);
      const headers = new Headers(data.headers);
      headers.set("Cache-Control", "no-store");
      if(path==="/" && request.mode==="navigate")
        headers.set("Content-Security-Policy", "default-src 'self'; style-src 'self' 'unsafe-inline'; connect-src 'self'; img-src 'self' blob:; frame-src 'self'; frame-ancestors 'self'; object-src 'none'; base-uri 'none'");
      const empty = request.method === "HEAD" || [204,205,304].includes(data.status);
      if (empty) finishBody();
      respond(new Response(empty ? null : body, {status:data.status,headers}));
    } else if (data.type === "data") {
      if (streamOpen && responded) controller.enqueue(data.data);
    } else if (data.type === "end" || data.type === "error") {
      if (!responded) respond(new Response(null,{status:502}));
      finishBody(data.type === "error" ? new Error("远程连接中断") : undefined);
      stop(false);
    }
  };
  function respond(value) {
    responded = true;
    listener(value);
  }
  function finishBody(error) {
    if (!streamOpen) return;
    streamOpen = false;
    if (error) controller.error(error);
    else controller.close();
  }
  function stop(tellParent=true) {
    if (stopped) return;
    stopped = true;
    clearTimeout(timeout);
    request.signal.removeEventListener("abort",abort);
    if (!responded) respond(new Response(null,{status:502}));
    finishBody();
    if(tellParent)port1.postMessage({type:"cancel"});
    uploadDone?.(false);
    void reader?.cancel().catch(()=>{});
    port1.close();
  }
  function abort() { stop(); }
  request.signal.addEventListener("abort",abort,{once:true});
  if(request.signal.aborted) {
    port2.close();
    stop(false);
    return response;
  }
  parent.postMessage({type:"portal-fetch",tab,path,method:request.method,headers,body:initial.length>0},[port2]);
  if(initial.length)void (async()=>{
    for (let value=initial.shift();value && !stopped;value=initial.shift() ?? (reader && await nextChunk(reader))) {
      for(let i=0;i<value.length;i+=32768) {
        const accepted=new Promise(resolve=>{uploadDone=resolve;});
        port1.postMessage({type:"upload",data:value.slice(i,i+32768)});
        if(!await accepted)return;
      }
    }
    if (!stopped) port1.postMessage({type:"upload-end"});
  })().catch(()=>stop());
  return response;
}
