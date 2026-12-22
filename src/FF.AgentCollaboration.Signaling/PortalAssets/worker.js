importScripts("/portal/proxy.js");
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
