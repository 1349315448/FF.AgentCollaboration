self.addEventListener("install",()=>self.skipWaiting());
self.addEventListener("activate",event=>event.waitUntil(self.clients.claim()));

// 工作台会话与项目数据保持网络在线，不写入浏览器离线缓存。
self.addEventListener("fetch",event=>{
  if(event.request.mode!=="navigate")return;
  event.respondWith(fetch(event.request).catch(()=>new Response("工作台离线，请恢复网络后重试。",{
    status:503,headers:{"Content-Type":"text/plain; charset=utf-8"}
  })));
});
