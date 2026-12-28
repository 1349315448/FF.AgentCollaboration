interface ReplayPane {
  socket?:WebSocket;
  generation?:string;
  view?:{effectiveTerminalMode?:string};
  element:{hidden:boolean};
  surface:{hidden:boolean};
  term:{
    resize(cols:number,rows:number):void;
    write(bytes:Uint8Array,after:()=>void):void;
    scrollToBottom():void;
  };
  revision:number;
  replayThrough:number;
  replaying:boolean;
}

type Boundary={cols:number;rows:number;replayThrough:number};
type Hook<T>=(pane:T)=>void;

// Only the platform owns its prompt independently of xterm. A native PTY always drains.
export function deferTerminal(pane:ReplayPane){
  return pane.view?.effectiveTerminalMode==="platform" && (pane.element.hidden || pane.surface.hidden);
}

// Match TerminalSession's retained byte budget. One contiguous buffer also bounds tiny frames.
const limit=524_288;
class Pending {
  bytes=new Uint8Array(0);
  size=0;
  through=0;
  last=0;
  overflow=false;
  boundary?:Boundary;
  constructor(readonly socket:WebSocket,readonly generation?:string){}
  append(data:Uint8Array,revision:number,replayThrough:number){
    if(this.overflow)return;
    const end=this.size+data.length;
    if(end>limit){
      this.bytes=new Uint8Array(0);
      this.overflow=true;
      return;
    }
    if(end>this.bytes.length){
      const next=new Uint8Array(Math.min(limit,Math.max(8192,end,this.bytes.length*2)));
      next.set(this.bytes);
      this.bytes=next;
    }
    this.bytes.set(data,this.size);
    this.size=end;
    this.last=revision;
    if(revision===replayThrough)this.through=end;
  }
}
const pending=new WeakMap<ReplayPane,Pending>();
export function resetReplay(pane:ReplayPane){
  pending.delete(pane);
  pane.replayThrough=0;
  pane.replaying=true;
  pane.revision=0;
}

function bufferFor(pane:ReplayPane,socket:WebSocket){
  let buffer=pending.get(pane);
  if(!buffer || buffer.socket!==socket || buffer.generation!==pane.generation){
    buffer=new Pending(socket,pane.generation);
    pending.set(pane,buffer);
  }
  return buffer;
}

export function startReplay(pane:ReplayPane,boundary:Boundary){
  pending.delete(pane);
  if(pane.socket && deferTerminal(pane))bufferFor(pane,pane.socket).boundary=boundary;
  else pane.term.resize(boundary.cols,boundary.rows);
  pane.replayThrough=boundary.replayThrough;
  pane.replaying=boundary.replayThrough>0;
}

// xterm owns the write queue. Only its completion callback may advance this socket's watermark.
function write<T extends ReplayPane>(pane:T,socket:WebSocket,bytes:Uint8Array,revision:number,keepBottom:boolean,
  fit:Hook<T>,report:Hook<T>,schedule:Hook<T>){
  const generation=pane.generation;
  pane.term.write(bytes,()=>{
    if(pane.socket!==socket || pane.generation!==generation)return;
    pane.revision=revision;
    const caughtUp=pane.replaying && revision>=pane.replayThrough;
    if(caughtUp){
      pane.replaying=false;
      fit(pane);
    }
    if(keepBottom && !deferTerminal(pane))pane.term.scrollToBottom();
    if(caughtUp)report(pane);
    else if(!pane.replaying)schedule(pane);
  });
}

export function writeFrame<T extends ReplayPane>(pane:T,socket:WebSocket,data:ArrayBuffer,keepBottom:boolean,
  fit:Hook<T>,report:Hook<T>,schedule:Hook<T>){
  if(pane.socket!==socket)return;
  const revision=Number(new DataView(data).getBigInt64(0,true));
  const bytes=new Uint8Array(data,8);
  if(deferTerminal(pane)){
    bufferFor(pane,socket).append(bytes,revision,pane.replayThrough);
    return;
  }
  write(pane,socket,bytes,revision,keepBottom,fit,report,schedule);
}

export function resumeFrames<T extends ReplayPane>(pane:T,keepBottom:()=>boolean,
  fit:Hook<T>,report:Hook<T>,schedule:Hook<T>,reconnect:Hook<T>){
  const buffer=pending.get(pane);
  if(!buffer || deferTerminal(pane))return;
  pending.delete(pane);
  const {socket,generation,boundary,bytes,size,through,last,overflow}=buffer;
  if(pane.socket!==socket || pane.generation!==generation)return;
  // A suffix alone is not a valid VT stream. Re-subscribe once for the host's modes and replay.
  if(overflow){reconnect(pane);return;}
  if(boundary)pane.term.resize(boundary.cols,boundary.rows);
  const follow=keepBottom();
  // Preserve the historical/live boundary even when both segments arrived off screen.
  if(through)write(pane,socket,bytes.subarray(0,through),pane.replayThrough,follow,fit,report,schedule);
  if(size>through)write(pane,socket,bytes.subarray(through,size),last,follow,fit,report,schedule);
}
