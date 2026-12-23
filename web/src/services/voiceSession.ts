import {openWorkbenchSocket} from "./workbenchPage";
import {setVoiceCallActive} from "./notificationChime";

import {openMicrophone} from "./voiceMicrophone";
import {openVoiceView} from "./voiceViews";
import {answerMs,stopBriefing} from "./voiceBriefing";
import {chimeSettings} from "./notificationChime";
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

export function callVoice(mode:Mode,events:CallEvents,briefing?:string){
  stopBriefing();
  const continuous=mode==="continuous";
  const context=new AudioContext();
  const url=new URL("/api/voice/session",location.href);
  url.protocol=location.protocol==="https:"?"wss:":"ws:";
  url.searchParams.set("mode",mode);
  if(selectedTopicId)url.searchParams.set("topic",selectedTopicId);
  url.searchParams.set("view",document.getElementById("group-chat-input")?.getClientRects().length?"chat":"terminal");
  if(briefing)url.searchParams.set("briefing",briefing);
  let socket:ReturnType<typeof openWorkbenchSocket>|undefined;
  let onset=0,flash=0;
  const answerTimeout=briefing?window.setTimeout(()=>{if(!socket)finish();},answerMs):0;
  let switching:{id:string;controller:AbortController}|undefined;
  let mic:MediaStream|undefined,node:ScriptProcessorNode|undefined;
  let ended=false,released=false,rate=0,samples=0,playUntil=0,draining=false;
  const pending:Float32Array[]=[];
  let timeout=0,muted=false,playing=false;
  // 只在播放时钟抵达对应 PCM 片段时显示该帧音量，网络突发不会提前跳动。
  const playback:{at:number;level:number}[]=[];
  let animation=0;
  function animate(){
    animation=0;
    if(ended)return;
    let level:number|undefined;
    while(playback.length&&playback[0].at<=context.currentTime)level=playback.shift()!.level;
    if(level!==undefined&&!muted)events.level?.(level);
    if(playback.length)animation=requestAnimationFrame(animate);
  }
  let phase="聆听中",since=performance.now(),firstSound=0,lastSample=0,lastLabel="";
  function progress(next:string){
    clearTimeout(flash);phase=next;since=performance.now();firstSound=0;
    refresh();
  }
  function refresh(){
    if(!continuous||ended||playing||muted)return;
    const now=performance.now();
    if(now-lastSample>250)events.level?.(0);
    let label=phase;
    if(!socket&&briefing)label="等你接话";
    else if(!rate)label="连接中";
    else if(!mic)label="请允许麦克风";
    else if(phase==="聆听中"&&now-Math.max(lastSample,since)>3000)label="未识别";
    else if(phase==="聆听中"){
      if(firstSound && now-firstSound>=4000)label="未识别";
      else if(!firstSound && now-since>=4000)label="未识别";
    }else if(phase==="理解中" && now-since>=8000)label="未识别";
    if(lastLabel!==label){lastLabel=label;events.status(label);}
  }
  const monitor=continuous?window.setInterval(refresh,300):0;
  let connectTimeout=0;
  function syncMic(){
    mic?.getAudioTracks().forEach(track=>track.enabled=!muted&&!playing);
  }
  function setMuted(value:boolean){
    if(ended)return;
    muted=value;
    if(muted){pending.length=0;events.level?.(0);}
    else if(phase==="聆听中")progress(phase);
    syncMic();
  }
  setVoiceCallActive(true);
  function stopMic(){
    mic?.getTracks().forEach(track=>track.stop());
    if(node){node.onaudioprocess=null;node.disconnect();}
  }
  function finish(message="",draft?:Draft){
    if(ended)return;
    ended=true;cancelAnimationFrame(animation);playback.length=0;
    switching?.controller.abort();
    clearTimeout(connectTimeout);
    clearInterval(monitor);clearTimeout(flash);clearTimeout(answerTimeout);
    events.level?.(0);
    clearTimeout(timeout);
    pending.length=0;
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
  function push(data:Float32Array){
    if(ended||released||muted||playing||switching||context.currentTime<playUntil)return;
    if(continuous){
      lastSample=performance.now();
      const level=microphoneLevel(data);
      events.level?.(level);
      if(level && !firstSound)firstSound=lastSample;
      // Standby keeps only a short local pre-roll. Silence never opens a provider session.
      if(briefing&&!socket){
        onset=level>.24?onset+data.length:0;
        if(pending.length*data.length>context.sampleRate*.4)pending.shift();
        if(onset<context.sampleRate*.12){pending.push(data.slice());return;}
        clearTimeout(answerTimeout);connect();
      }
      refresh();
    }
    samples+=data.length;
    if(rate)send("audio",pcm(data,context.sampleRate/rate));
    else if(samples<context.sampleRate*10)pending.push(data.slice());
    else finish("语音连接超时");
  }
  function release(){
    if(continuous||released||ended)return;
    released=true;stopMic();
    if(samples<context.sampleRate*.12){cancel();return;}
    if(rate)send("commit");
    events.status("等待回答");
  }
  function play(data:string){
    const raw=atob(data);
    const buffer=context.createBuffer(1,raw.length/2,24000);
    const target=buffer.getChannelData(0);
    for(let i=0;i<target.length;i++)target[i]=((raw.charCodeAt(i*2+1)<<24|raw.charCodeAt(i*2)<<16)>>16)/32768;
    const source=context.createBufferSource();
    source.buffer=buffer;source.connect(context.destination);
    const at=Math.max(context.currentTime,playUntil);
    source.start(at);playUntil=at+buffer.duration;
    if(continuous){
      playing=true;syncMic();
      for(let i=0;i<target.length;i+=960){
        playback.push({at:at+i/24000,level:microphoneLevel(target.subarray(i,i+960))});
      }
      if(!animation)animation=requestAnimationFrame(animate);
    }
    events.status("正在播放");
    source.onended=()=>{
      source.disconnect();
      if(ended||context.currentTime+.005<playUntil)return;
      if(draining)finish();
      else if(continuous){
        playing=false;cancelAnimationFrame(animation);animation=0;playback.length=0;events.level?.(0);syncMic();
        lastLabel="";
        progress("聆听中");
        if(muted)events.status("聆听中");
      }
    };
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
        progress("聆听中");
        for(const data of pending)send("audio",pcm(data,context.sampleRate/rate));
        pending.length=0;
        if(released)send("commit");
      }else if(msg.type==="stage"){
        progress(msg.text);
        if(msg.text.startsWith("已切 ")||msg.text==="已打开"){
          if(chimeSettings().enabled&&context.state==="running"){
            const sound=context.createOscillator(),gain=context.createGain(),at=context.currentTime;
            sound.frequency.value=660;gain.gain.setValueAtTime(.022,at);
            gain.gain.exponentialRampToValueAtTime(.0001,at+.15);
            sound.connect(gain).connect(context.destination);
            sound.onended=()=>{sound.disconnect();gain.disconnect();};
            sound.start();sound.stop(at+.16);
          }
          flash=window.setTimeout(()=>progress("聆听中"),2000);
        }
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
      }else if(msg.type==="speech"){
        if(briefing&&!msg.active){released=true;stopMic();}
        progress(msg.active?"聆听中":"理解中");
      }
      else if(msg.type==="no-audio")finish("未识别");
      else if(msg.type==="audio")play(msg.data);
      else if(msg.type==="silence")events.silence(msg.seconds);
      else if(msg.type==="card")finish("",{card:msg.card,topic:msg.topic,recipient:msg.recipient,node:msg.node});
      else if(msg.type==="end"){
        if(msg.outcome==="executed"){
          if(playUntil>context.currentTime){
            draining=true;
            timeout=window.setTimeout(()=>finish(),(playUntil-context.currentTime)*1000+200);
          }else finish();
        }else finish(msg.outcome==="quota_exhausted"?"额度已尽":msg.outcome==="blocked"?"无权限":
          msg.outcome==="cancelled"?"已结束":"已断开");
      }
    };
    channel.onclose=()=>{if(!draining)finish("已断开");};
    channel.onerror=()=>finish("已断开");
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
      if(continuous)refresh();
      else if(!playing)events.status("正在录音");
    }catch{finish("无法使用麦克风，请检查浏览器权限");}
  }
  if(!briefing)connect();
  else events.status("等你接话");
  void capture();
  return {cancel,release,setMuted};
}
