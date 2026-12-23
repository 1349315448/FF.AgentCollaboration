import {openWorkbenchSocket} from "./workbenchPage";
import {setVoiceCallActive} from "./notificationChime";

export type Mode="ptt"|"continuous";
export interface Card {confirmCardId:string;topicId:string;recipientId:string;version:string;expiresAt:string;body:string}
export interface Draft {card:Card;topic:string;recipient:string}
interface CallEvents {
  status:(text:string)=>void;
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
  const socket=openWorkbenchSocket(url);
  let mic:MediaStream|undefined,node:ScriptProcessorNode|undefined;
  let ended=false,released=false,rate=0,samples=0,playUntil=0,draining=false;
  const pending:Float32Array[]=[];
  let timeout=0,muted=false,playing=false;
  let phase="聆听中",since=performance.now(),firstSound=0,lastSample=0,lastLabel="";
  function progress(next:string){
    phase=next;since=performance.now();firstSound=0;
    refresh();
  }
  function refresh(){
    if(!continuous||ended||playing||muted)return;
    const now=performance.now();
    if(now-lastSample>250)events.level?.(0);
    let label=phase;
    if(!rate)label="连接中";
    else if(!mic)label="请允许麦克风";
    else if(now-Math.max(lastSample,since)>3000)label="未采到音频，请检查麦克风";
    else if(phase==="聆听中"){
      if(firstSound && now-firstSound>=4000)label="有收音，服务未识别语音";
      else if(!firstSound && now-since>=4000)label="未检测到声音";
    }else if(phase==="等待回复" && now-since>=8000)label="服务暂未回复";
    if(lastLabel!==label){lastLabel=label;events.status(label);}
  }
  const monitor=continuous?window.setInterval(refresh,300):0;
  const connectTimeout=window.setTimeout(()=>{if(!rate)finish("语音服务连接超时，已挂断");},12000);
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
    ended=true;
    clearTimeout(connectTimeout);
    clearInterval(monitor);
    events.level?.(0);
    clearTimeout(timeout);
    pending.length=0;
    stopMic();
    socket.close();
    void context.close();
    setVoiceCallActive(false);
    events.end(message,draft);
  }
  function send(type:string,data?:string){
    if(socket.readyState===WebSocket.OPEN)socket.send(JSON.stringify({type,data}));
  }
  function cancel(){
    if(!ended)send("cancel");
    finish();
  }
  function push(data:Float32Array){
    if(ended||released||muted||playing||context.currentTime<playUntil)return;
    if(continuous){
      lastSample=performance.now();
      const level=microphoneLevel(data);
      events.level?.(level);
      if(level && !firstSound)firstSound=lastSample;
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
    if(continuous){playing=true;events.level?.(0);syncMic();}
    events.status("正在播放");
    source.onended=()=>{
      source.disconnect();
      if(ended||context.currentTime+.005<playUntil)return;
      if(draining)finish();
      else if(continuous){
        playing=false;syncMic();
        lastLabel="";
        progress("聆听中");
        if(muted)events.status("聆听中");
      }
    };
  }
  socket.onmessage=e=>{
    if(ended)return;
    const msg=JSON.parse(e.data);
    if(msg.type==="ready"){
      clearTimeout(connectTimeout);
      rate=msg.rate;
      progress("聆听中");
      for(const data of pending)send("audio",pcm(data,context.sampleRate/rate));
      pending.length=0;
      if(released)send("commit");
    }else if(msg.type==="speech")progress(msg.active?"已检测到语音":"等待回复");
    else if(msg.type==="no-audio")finish("服务未返回语音，请检查模型或重试");
    else if(msg.type==="audio")play(msg.data);
    else if(msg.type==="silence")events.silence(msg.seconds);
    else if(msg.type==="card")finish("",{card:msg.card,topic:msg.topic,recipient:msg.recipient});
    else if(msg.type==="end"){
      if(msg.outcome==="executed"){
        if(playUntil>context.currentTime){
          draining=true;
          timeout=window.setTimeout(()=>finish(),(playUntil-context.currentTime)*1000+200);
        }else finish();
      }else finish(msg.message);
    }
  };
  socket.onclose=()=>{if(!draining)finish("语音连接已断开");};
  socket.onerror=()=>finish("语音连接失败");
  async function capture(){
    try{
      void context.resume().catch(()=>finish("请允许播放声音"));
      const stream=await navigator.mediaDevices.getUserMedia({audio:{
        echoCancellation:true,noiseSuppression:true,autoGainControl:true
      }});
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
  void capture();
  return {cancel,release,setMuted};
}
