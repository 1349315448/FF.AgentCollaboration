export type ChimeKind="approval"|"interrupt"|"reply";
export interface ChimeSettings {enabled:boolean;approval:boolean;interrupt:boolean;reply:boolean}
const defaults:ChimeSettings={enabled:true,approval:true,interrupt:true,reply:false};
const key="ff.notificationChime.v1";
export function chimeSettings():ChimeSettings {
  try {
    const stored=JSON.parse(localStorage.getItem(key)??"{}");
    return Object.fromEntries(Object.entries(defaults).map(([k,v])=>[k,typeof stored[k]==="boolean"?stored[k]:v])) as unknown as ChimeSettings;
  }catch{return {...defaults};}
}
export function saveChimes(value:ChimeSettings){
  localStorage.setItem(key,JSON.stringify(value));
  if(!value.enabled)pendingWarmup?.cancel();
}
let active=false,audio:AudioContext|undefined,last=-Infinity;
const tones={approval:[523,698],interrupt:[330,247],reply:[660]};
const sounding=new Set<OscillatorNode>();
export function voiceCallActive(){return active;}
export function setVoiceCallActive(value:boolean){
  active=value;
  if(value){
    pendingWarmup?.cancel();
    for(const node of sounding)node.stop();
  }
}
function context(){
  if(!audio || audio.state==="closed")audio=new AudioContext();
  return audio;
}
// A short idle gap between composition events is not enough for cold audio startup.
// Only a real click/key can arm it. A fresh notification can use that grant early.
let pendingWarmup:{cancel:()=>void;warm:()=>void}|undefined;
export function bindChimeGestures(){
  const activity=["pointermove","pointerdown","input","compositionupdate","wheel"];
  let timer:number|undefined,idle:number|undefined,quietUntil=0;
  function cancel(){
    if(timer!==undefined)window.clearTimeout(timer);
    if(idle!==undefined)window.cancelIdleCallback(idle);
    timer=idle=undefined;
    for(const type of activity)window.removeEventListener(type,postpone,true);
    if(pendingWarmup?.cancel===cancel)pendingWarmup=undefined;
  }
  function warm(){
    cancel();
    if(!document.hidden)unlockChimes();
  }
  function postpone(event:Event){
    if(event.isTrusted)quietUntil=performance.now()+400;
  }
  function checkQuiet(){
    timer=idle=undefined;
    const remaining=quietUntil-performance.now();
    if(remaining>0)timer=window.setTimeout(checkQuiet,remaining);
    else if(typeof window.requestIdleCallback==="function"){
      idle=window.requestIdleCallback(()=>{
        if(performance.now()<quietUntil)checkQuiet();
        else warm();
      },{timeout:500});
    }else warm();
  }
  function gesture(event:Event){
    if(!event.isTrusted || active || audio?.state==="running" || document.hidden)return;
    // Some browsers only allow resume() synchronously during the next gesture.
    if(audio && audio.state!=="closed"){unlockChimes();return;}
    postpone(event);
    if(pendingWarmup || !chimeSettings().enabled)return;
    pendingWarmup={cancel,warm};
    for(const type of activity)window.addEventListener(type,postpone,{capture:true,passive:true});
    checkQuiet();
  }
  window.addEventListener("click",gesture,true);
  window.addEventListener("keydown",gesture,true);
  document.addEventListener("visibilitychange",cancel);
  return ()=>{
    cancel();
    window.removeEventListener("click",gesture,true);
    window.removeEventListener("keydown",gesture,true);
    document.removeEventListener("visibilitychange",cancel);
  };
}

export function unlockChimes(){
  if(active || !chimeSettings().enabled || typeof AudioContext==="undefined")return;
  try{
    const ctx=context();
    if(ctx.state==="suspended")void ctx.resume().catch(()=>{ /* browser may require another gesture */ });
  }catch{ /* preview reports unavailable output */ }
}
export function voiceFeedback(){
  if(chimeSettings().enabled)void playChime("reply",true).catch(()=>console.warn("提示音不可用"));
}
export async function previewChime(kind:ChimeKind){
  if(active)throw Error("通话中已静音");
  await playChime(kind);
}
async function playChime(kind:ChimeKind,voiceResult=false){
  if(typeof AudioContext==="undefined")throw Error("当前浏览器不支持提示音");
  const ctx=context();
  if(ctx.state!=="running")await ctx.resume();
  if((active && !voiceResult) || ctx.state!=="running")return;
  tones[kind].forEach((hz,index)=>{
    const node=ctx.createOscillator(),gain=ctx.createGain(),t=ctx.currentTime+index*.17;
    node.type="sine";node.frequency.value=hz;
    gain.gain.setValueAtTime(0,t);
    gain.gain.linearRampToValueAtTime(kind==="reply"?.025:.065,t+.02);
    gain.gain.exponentialRampToValueAtTime(.0001,t+.23);
    node.connect(gain).connect(ctx.destination);
    sounding.add(node);node.onended=()=>{sounding.delete(node);node.disconnect();gain.disconnect();};
    node.start(t);node.stop(t+.24);
  });
}
export function notifyChime(kinds:string[],now=performance.now()){
  if(active || now-last<10000 || (!pendingWarmup && audio?.state!=="running"))return;
  const config=chimeSettings();
  if(!config.enabled)return;
  const kind=(["interrupt","approval","reply"] as const).find(k=>config[k] &&
    (kinds.includes(k) || k==="reply" && kinds.includes("completed")));
  if(!kind)return;
  pendingWarmup?.warm();
  if(audio?.state!=="running")return;
  last=now;
  void previewChime(kind).catch(()=>console.warn("提示音播放失败"));
}

export function shouldAnnounce(kind:string,current:boolean,hidden:boolean,covered:boolean,cardVisible:boolean){
  if(kind==="approval"||kind==="interrupt")return !current || hidden || covered || !cardVisible;
  return !hidden && (!current || covered);
}
export function cardInView(id?:string){
  if(!id)return false;
  const value=CSS.escape(id);
  const el=document.querySelector<HTMLElement>(`.chat-message[data-message="${value}"],.chat-message[data-cards~="${value}"]`);
  const list=el?.closest(".chat-thread");
  if(!el || !list || el.classList.contains("chat-fold"))return false;
  const row=el.getBoundingClientRect(),area=list.getBoundingClientRect();
  const top=Math.max(0,row.top,area.top),bottom=Math.min(innerHeight,row.bottom,area.bottom);
  return bottom-top>=Math.min(26,row.height) && row.height>0 &&
    el.contains(document.elementFromPoint(row.left+row.width/2,(top+bottom)/2));
}
