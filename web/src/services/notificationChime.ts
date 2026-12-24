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
export function saveChimes(value:ChimeSettings){localStorage.setItem(key,JSON.stringify(value));}
let active=false,audio:AudioContext|undefined,last=-Infinity;
const tones={approval:[523,698],interrupt:[330,247],reply:[660]};
const sounding=new Set<OscillatorNode>();
export function voiceCallActive(){return active;}
export function setVoiceCallActive(value:boolean){
  active=value;
  if(value)for(const node of sounding)node.stop();
}
function context(){
  if(!audio || audio.state==="closed")audio=new AudioContext();
  return audio;
}
// Unlock only during a real gesture. Never replay queued sounds on a later gesture.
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
  if(active || now-last<10000 || audio?.state!=="running")return;
  const config=chimeSettings();
  if(!config.enabled)return;
  const kind=(["interrupt","approval","reply"] as const).find(k=>config[k] &&
    (kinds.includes(k) || k==="reply" && kinds.includes("completed")));
  if(!kind)return;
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
