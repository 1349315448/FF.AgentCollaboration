interface ReplayPane {
  socket?:WebSocket;
  term:{
    resize(cols:number,rows:number):void;
    write(bytes:Uint8Array,after:()=>void):void;
    scrollToBottom():void;
  };
  revision:number;
  replayThrough:number;
  replaying:boolean;
}

export function startReplay(pane:ReplayPane,boundary:{cols:number;rows:number;replayThrough:number}){
  pane.term.resize(boundary.cols,boundary.rows);
  pane.replayThrough=boundary.replayThrough;
  pane.replaying=boundary.replayThrough>0;
}

// xterm owns the write queue. Only its completion callback may advance this socket's watermark.
export function writeFrame<T extends ReplayPane>(pane:T,socket:WebSocket,data:ArrayBuffer,keepBottom:boolean,
  fit:(pane:T)=>void,report:(pane:T)=>void,schedule:(pane:T)=>void){
  if(pane.socket!==socket)return;
  const revision=Number(new DataView(data).getBigInt64(0,true));
  pane.term.write(new Uint8Array(data,8),()=>{
    if(pane.socket!==socket)return;
    pane.revision=revision;
    const caughtUp=pane.replaying && revision>=pane.replayThrough;
    if(caughtUp){
      pane.replaying=false;
      fit(pane);
    }
    if(keepBottom)pane.term.scrollToBottom();
    if(caughtUp)report(pane);
    else if(!pane.replaying)schedule(pane);
  });
}
