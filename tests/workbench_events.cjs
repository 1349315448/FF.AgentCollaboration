// Browser fixture only. Feed the same SSE input as a legacy full refresh.
module.exports=function captureEvents(){
  const Native=window.EventSource;
  window.EventSource=class extends Native{
    constructor(url,options){
      super(url,options);
      if(new URL(url,location.href).pathname==="/api/events")
        window.fixtureRefresh=()=>this.dispatchEvent(new MessageEvent("message",{data:"state"}));
    }
  };
};
