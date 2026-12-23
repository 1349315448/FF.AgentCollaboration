import {openWorkbenchSocket} from "./workbenchPage";
import {openMicrophone} from "./voiceMicrophone";
import {notifyChime,voiceCallActive} from "./notificationChime";
import type {GlobalNotice} from "../store/notifications";

const key="ff.voiceBriefing.v1";
export const answerMs=12000;
const subscribers=new Set<()=>void>();
export function subscribeBriefing(fn:()=>void){subscribers.add(fn);return ()=>{subscribers.delete(fn);};}
const update=()=>subscribers.forEach(fn=>fn());
export function briefingEnabled(){try{return localStorage.getItem(key)==="true";}catch{return false;}}
export function saveBriefing(value:boolean){
  localStorage.setItem(key,String(value));
  if(!value)leaveStandby();
  update();
}

// Explicit opt-in lives only on this page. The guard socket holds no provider connection.
let guard:ReturnType<typeof openWorkbenchSocket>|undefined;
let topics=new Set<string>(),epoch=0,last=-Infinity,unlocked=false,address="";
let spokenId="";
let speaking:SpeechSynthesisUtterance|undefined;
let permission:PermissionStatus|undefined;
let listener:((topic:string)=>void)|undefined;
let timeout=0;
export function briefingNotice(){return speaking?spokenId:"";}
export function standby(){return !!guard;}
export function setAddress(name:string){address=name;}
export function unlockBriefing(e:Event){if(e.isTrusted)unlocked=true;}
export function stopBriefing(){
  if(!speaking)return;
  speaking=undefined;clearTimeout(timeout);window.speechSynthesis.cancel();update();
}
export function leaveStandby(){
  epoch++;
  if(permission)permission.onchange=null;
  permission=undefined;
  topics.clear();
  const old=guard;
  guard=undefined;
  old?.close();
  stopBriefing();
  if(old)window.dispatchEvent(new Event("ff:standby-off"));
  update();
}
export async function armStandby(){
  if(!briefingEnabled()||!unlocked||document.hidden||voiceCallActive()||!localVoice())
    throw Error("请先开启本地汇报并确认设备有中文离线语音");
  if(guard)return;
  const id=++epoch;
  const stream=await openMicrophone();
  stream.getTracks().forEach(t=>t.stop());
  const status=await navigator.permissions?.query({name:"microphone" as PermissionName}).catch(()=>undefined);
  if(id!==epoch||document.hidden||!briefingEnabled()||status?.state==="denied")return;
  const url=new URL("/api/voice/session?mode=standby",location.href);
  url.protocol=location.protocol==="https:"?"wss:":"ws:";
  const ws=openWorkbenchSocket(url);
  guard=ws;
  permission=status;
  if(status)status.onchange=()=>{if(status.state!=="granted")leaveStandby();};
  return new Promise<void>((resolve,reject)=>{
    const fail=()=>{
      clearTimeout(timer);
      if(guard===ws)leaveStandby();
      reject(Error("请检查语音密钥和小组授权，再手动开启"));
    };
    const timer=window.setTimeout(fail,8000);
    ws.onmessage=e=>{
      const data=JSON.parse(e.data);
      if(guard!==ws||data.type!=="standby"){fail();return;}
      clearTimeout(timer);topics=new Set<string>(data.topics);update();resolve();
    };
    ws.onerror=ws.onclose=fail;
  });
}
export function bindAnswer(start:(topic:string)=>void){
  listener=start;
  return ()=>{listener=undefined;leaveStandby();unlocked=false;};
}

function localVoice(){
  if(typeof SpeechSynthesisUtterance==="undefined")return;
  return window.speechSynthesis?.getVoices().find(v=>v.localService&&/^zh(?:-|_|$)/i.test(v.lang));
}
function safeLabel(value?:string){
  const name=value?.replace(/^@/,"");
  return name&&/^[\p{Script=Han}A-Za-z]{1,12}$/u.test(name)?name:"";
}
export function briefingText(kind:string,sender?:string,name?:string){
  const who=safeLabel(sender),prefix=safeLabel(name);
  const text=kind==="approval"?"有新待审批":kind==="interrupt"?"有任务异常停工":
    kind==="completed"?(who?who+"完成了任务":"有任务已完成"):"";
  return text&&prefix?prefix+"，"+text:text;
}
export function brief(notices:GlobalNotice[],now=performance.now()){
  if(!briefingEnabled()||!unlocked||document.hidden||voiceCallActive()||speaking||now-last<15000)return false;
  const item=notices.find(n=>n.topicId&&briefingText(n.kind));
  if(!item)return false;
  const synth=window.speechSynthesis;
  try{
    const voice=localVoice();
    if(!voice||synth.speaking||synth.pending)return false;
    const msg=new SpeechSynthesisUtterance(briefingText(item.kind,item.sender,address));
    msg.voice=voice;msg.lang=voice.lang;
    const id=epoch;
    const finish=(ok:boolean)=>{
      if(speaking!==msg)return;
      clearTimeout(timeout);speaking=undefined;update();
      if(voiceCallActive()||document.hidden||id!==epoch||!briefingEnabled())return;
      if(!ok){notifyChime([item.kind]);return;}
      if(guard&&item.topicId&&topics.has(item.topicId))listener?.(item.topicId);
    };
    msg.onend=()=>finish(true);msg.onerror=()=>finish(false);
    spokenId=item.id;speaking=msg;update();
    timeout=window.setTimeout(()=>{if(speaking===msg){stopBriefing();notifyChime([item.kind]);}},9000);
    synth.speak(msg);last=now;
    return true;
  }catch{stopBriefing();return false;}
}
