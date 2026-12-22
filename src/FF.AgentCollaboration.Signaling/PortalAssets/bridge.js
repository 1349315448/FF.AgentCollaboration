// Only loaded by /portal/bridge. The app has no network fallback for API calls.
(() => {
  const tab=new URLSearchParams(location.search).get("tab");
  const target={postMessage(message,ports) {
    parent.postMessage({...message,type:"portal-bridge"},location.origin,ports);
  }};
  window.fetch=async(input,init)=>{
    const request=new Request(input,init);
    const url=new URL(request.url);
    if(parent===window || !tab || url.origin!==location.origin || !url.pathname.startsWith("/api/"))
      throw new TypeError("远程工作台仅支持当前连接的工作台请求。");
    return proxy(request,target,tab,url.pathname+url.search);
  };

  // Both workbench streams use unnamed SSE data events. Reconnect only these GETs.
  class PortalEvents {
    static CLOSED=2;
    readyState=0;
    constructor(path) {
      this.path=path;
      void this.listen();
    }
    close() {
      this.readyState=2;
      clearTimeout(this.timer);
      this.controller?.abort();
    }
    async listen() {
      this.controller=new AbortController();
      try {
        const response=await fetch(this.path,{headers:{Accept:"text/event-stream"},signal:this.controller.signal});
        if(!response.ok || !response.body) throw new Error();
        const reader=response.body.getReader(), decoder=new TextDecoder();
        let buffer="", lines=[];
        if(this.readyState===2)return;
        this.readyState=1;
        while(this.readyState===1) {
          const {value,done}=await reader.read();
          if(done || this.readyState!==1)break;
          buffer+=decoder.decode(value,{stream:true});
          let end;
          while((end=buffer.indexOf("\n"))>=0 && this.readyState===1) {
            const line=buffer.slice(0,end).replace(/\r$/,"");
            buffer=buffer.slice(end+1);
            if(line.startsWith("data:")) lines.push(line.slice(5).replace(/^ /,""));
            if(!line && lines.length) {
              const event=new MessageEvent("message",{data:lines.join("\n")});
              lines=[];
              this.onmessage?.(event);
            }
          }
        }
      } catch { /* A broken stream and EOF both invalidate the subscription. */ }
      if(this.readyState===2)return;
      this.controller.abort();
      this.readyState=0;
      this.onerror?.(new Event("error"));
      if(this.readyState!==2)this.timer=setTimeout(()=>this.listen(),1500);
    }
  }
  window.EventSource=PortalEvents;
})();
