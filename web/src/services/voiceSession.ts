import {openWorkbenchSocket} from "./workbenchPage";
import {setVoiceCallActive,voiceFeedback} from "./notificationChime";

import {openMicrophone} from "./voiceMicrophone";
import {openVoiceView} from "./voiceViews";
import {selectedTopicId} from "../store/workbenchStore";

export type Mode="ptt"|"continuous";
export interface Card {confirmCardId:string;topicId:string;recipientId:string;version:string;expiresAt:string;body:string;external:boolean}
export interface Draft {card:Card;topic:string;recipient:string;node?:string}
interface CallEvents {
  status:(text:string)=>void;
  link:(href:string)=>void;
  level?:(value:number)=>void;
  silence:(seconds:number)=>void;
  end:(text:string,draft?:Draft)=>void;
}

// RMS of this one capture block. Ignore quiet background noise and compress loud peaks.
export function microphoneLevel(data:Float32Array){
  let sum=0;
  for(const sample of data)sum+=sample*sample;
  const rms=Math.sqrt(sum/data.length);
  return rms>.008?Math.min(1,Math.sqrt(rms*4)):0;
}

function pcm(data:Float32Array,ratio:number){
  let result="";
  for(let i=0;i<Math.floor(data.length/ratio);i++){
    const n=Math.round(Math.max(-1,Math.min(1,data[Math.floor(i*ratio)]))*32767);
    result+=String.fromCharCode(n&255,(n>>8)&255);
  }
  return btoa(result);
}

export function callVoice(mode:Mode,events:CallEvents){
  const continuous=mode==="continuous";
  const context=new AudioContext();
  const url=new URL("/api/voice/session",location.href);
  url.protocol=location.protocol==="https:"?"wss:":"ws:";
  url.searchParams.set("mode",mode);
  if(selectedTopicId)url.searchParams.set("topic",selectedTopicId);
  url.searchParams.set("view",document.getElementById("group-chat-input")?.getClientRects().length?"chat":"terminal");
  let socket:ReturnType<typeof openWorkbenchSocket>|undefined;
  let flash=0;
  let switching:{id:string;controller:AbortController}|undefined;
  let mic:MediaStream|undefined,node:ScriptProcessorNode|undefined;
  let ended=false,released=false,rate=0,samples=0,paused=false;
  let quiet=0,onset=0,capturing=false;
  const leading:Float32Array[]=[];
  let connectTimeout=0,muted=false;
  function syncMic(){
    mic?.getAudioTracks().forEach(track=>track.enabled=!muted&&!paused);
  }
  function reset(){
    quiet=onset=samples=0;capturing=false;leading.length=0;
  }
  function setMuted(value:boolean){
    if(ended)return;
    muted=value;
    if(muted){
      if(capturing)send("discard");
      reset();events.level?.(0);
    }
    syncMic();
  }
  setVoiceCallActive(true);
  function stopMic(){
    mic?.getTracks().forEach(track=>track.stop());
    if(node){node.onaudioprocess=null;node.disconnect();}
  }
  function finish(message="",draft?:Draft){
    if(ended)return;
    ended=true;reset();switching?.controller.abort();
    clearTimeout(connectTimeout);clearTimeout(flash);events.level?.(0);
    stopMic();
    socket?.close();
    void context.close();
    setVoiceCallActive(false);
    events.end(message,draft);
  }
  function send(type:string,data?:string){
    if(socket?.readyState===WebSocket.OPEN)socket.send(JSON.stringify({type,data}));
  }
  function cancel(){
    if(!ended)send("cancel");
    finish();
  }
  function commit(){
    paused=true;syncMic();reset();events.level?.(0);
    send("commit");events.status("理解中");
  }
  // Detect sentence boundaries locally. Send no silent idle stream and never commit a partial muted phrase.
  function push(data:Float32Array){
    if(ended||released||muted||paused||!rate)return;
    const level=microphoneLevel(data);
    events.level?.(level);
    if(continuous&&!capturing){
      leading.push(data.slice());
      if(leading.length*data.length>context.sampleRate*.38)leading.shift();
      onset=level>.22?onset+data.length:0;
      if(onset<context.sampleRate*.10)return;
      capturing=true;
      for(const chunk of leading)append(chunk);
      leading.length=0;
      return;
    }
    append(data);
    quiet=level===0?quiet+data.length:0;
    if(continuous && (quiet>context.sampleRate*.75||samples>=context.sampleRate*25))commit();
  }
  function append(data:Float32Array){
    samples+=data.length;
    send("audio",pcm(data,context.sampleRate/rate));
  }
  function release(){
    if(continuous||released||ended)return;
    released=true;stopMic();
    if(samples<context.sampleRate*.12){cancel();return;}
    commit();
  }
  function resume(text:string){
    clearTimeout(flash);
    events.status(text||"聆听中");
    if(text)voiceFeedback();
    flash=window.setTimeout(()=>{
      if(ended)return;
      paused=false;syncMic();events.silence(-1);
      if(text)flash=window.setTimeout(()=>{if(!paused)events.status("聆听中");},4500);
      else events.status("聆听中");
    },text?500:0);
  }
  function connect(){
    const channel=openWorkbenchSocket(url);
    socket=channel;
    connectTimeout=window.setTimeout(()=>{if(!rate)finish("已断开");},12000);
    channel.onmessage=e=>{
      if(ended)return;
      const msg=JSON.parse(e.data);
      if(msg.type==="ready"){
        clearTimeout(connectTimeout);
        rate=msg.rate;
        events.status(mic?"聆听中":"请允许麦克风");
      }else if(msg.type==="stage"){
        clearTimeout(flash);
        events.status(msg.text);
      }else if(msg.type==="turn"){
        if(msg.text)resume(msg.text);
        else flash=window.setTimeout(()=>resume(""),1800);
      }else if(msg.type==="navigate"){
        switching?.controller.abort();
        const controller=new AbortController(),{requestId,topicId}=msg;
        switching={id:requestId,controller};
        const receipt=(ready:boolean)=>{
          if(controller.signal.aborted||ended||channel.readyState!==WebSocket.OPEN)return;
          switching=undefined;
          channel.send(JSON.stringify({type:"navigated",requestId,topicId,view:msg.view,ready}));
        };
        void openVoiceView(msg,controller.signal,events.link).then(receipt,()=>receipt(false));
      }else if(msg.type==="navigationExpired"&&switching?.id===msg.requestId){
        switching?.controller.abort();switching=undefined;
      }
      else if(msg.type==="silence")events.silence(msg.seconds);
      else if(msg.type==="card")finish("",{card:msg.card,topic:msg.topic,recipient:msg.recipient,node:msg.node});
      else if(msg.type==="end"){
        const failed=msg.outcome!=="executed"&&msg.outcome!=="cancelled";
        finish(msg.outcome==="quota_exhausted"?"额度已尽":msg.outcome==="cancelled"?"已结束":msg.message);
        if(failed)voiceFeedback();
      }
    };
    channel.onclose=channel.onerror=()=>{
      if(!ended){finish("已断开");voiceFeedback();}
    };
  }
  async function capture(){
    try{
      await context.resume();
      if(ended)return;
      const stream=await openMicrophone();
      if(ended||released){stream.getTracks().forEach(t=>t.stop());return;}
      mic=stream;syncMic();
      mic.getTracks().forEach(t=>t.onended=cancel);
      const source=context.createMediaStreamSource(stream);
      node=context.createScriptProcessor(2048,1,1);
      node.onaudioprocess=e=>push(e.inputBuffer.getChannelData(0));
      source.connect(node);node.connect(context.destination);
      if(rate)events.status("聆听中");
    }catch{finish("无法使用麦克风，请检查浏览器权限");}
  }
  connect();
  void capture();
  return {cancel,release,setMuted};
}
