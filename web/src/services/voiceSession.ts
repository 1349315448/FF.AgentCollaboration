import {openWorkbenchSocket} from "./workbenchPage";
import {setVoiceCallActive,voiceFeedback} from "./notificationChime";

import {openMicrophone} from "./voiceMicrophone";
import {openVoiceView} from "./voiceViews";
import {selectedTopicId} from "../store/workbenchStore";

import {mentionText,type ChatDraft} from "../components/chat/chatDraft";
import {VoiceQueue,type StepStatus} from "./voiceQueue";
import {VoiceEdits} from "./voiceEdits";
import {scene,composeSteps,confirmable,replyPost,startDictation,type Composition} from "./voiceEditor";

export type Mode="dictation"|"continuous";
export interface RecallState {preview?:string; history:{kind:string;result:string;time:number}[];undo:boolean;target?:string}
interface CallEvents {
  memory?:(state:RecallState)=>void;
  status:(text:string)=>void;
  link:(href:string)=>void;
  level?:(value:number)=>void;
  silence:(seconds:number)=>void;
  end:(text:string)=>void;
  steps:(labels:StepStatus[])=>void;
  choose:(edit?:Composition)=>void;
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
  const dictation=continuous?null:startDictation();
  const queue=new VoiceQueue(events.steps,finish);
  let destination=selectedTopicId;
  let previous:ChatDraft|undefined;
  let manualDraft=false;
  const edits=new VoiceEdits();
  let seq=0,revision=0,batch=0;
  let snapshot:ReturnType<typeof scene>|undefined;
  let recall:RecallState={history:[],undo:false};
  function update(info:Partial<RecallState>){
    recall={...recall,...info,undo:edits.count>0};
    events.memory?.(recall);
  }
  function detach(){
    forget();edits.reset();revision=0;previous=undefined;manualDraft=false;showChoices();queue.clear();
  }
  let grant:{draft:ChatDraft;ticket:string;until:number;field:HTMLTextAreaElement}|undefined;
  let expiryHint=0;
  function forget(){
    if(grant)grant.field.removeEventListener("blur",cancel);
    window.removeEventListener("blur",cancel);
    grant=undefined;
    clearTimeout(expiryHint);
  }
  function arm(draft:ChatDraft|undefined,ticket?:string){
    if(!draft||!ticket)return;
    const editor=confirmable(draft);
    if(!editor)return;
    grant={draft,ticket,until:performance.now()+15000,field:editor.field};
    editor.field.addEventListener("blur",cancel);
    window.addEventListener("blur",cancel);
    expiryHint=window.setTimeout(()=>{
      forget();
      if(!ended&&!paused){queue.clear();events.status("请手动发送");}
    },15000);
    return ticket;
  }
  let navigating=false;
  let expiry=0;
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
  let options:Composition|undefined;
  let quietNeeded=0;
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
  function finish(message=""){
    if(ended)return;
    ended=true;forget();reset();clearTimeout(expiry);dictation?.clear();queue.clear();
    window.removeEventListener("ff:voice-stop",cancel);
    window.removeEventListener("ff:voice-layout",layout);
    if(dictation)document.removeEventListener("selectionchange",checkSelection);
    events.choose();switching?.controller.abort();
    clearTimeout(connectTimeout);clearTimeout(flash);events.level?.(0);
    stopMic();
    socket?.close();
    void context.close();
    setVoiceCallActive(false);
    edits.reset();
    events.end(message);
  }
  function send(type:string,data?:string,ticket?:string){
    if(socket?.readyState!==WebSocket.OPEN)return;
    const action=continuous && ["commit","choose","undo"].includes(type);
    if(action){snapshot=scene(edits.count);seq++;}
    const meta=action?{seq,revision,batch,scene:snapshot!.info}:type==="composed"?
      {seq,revision:++revision,filled:previous?!!previous.text.slice(mentionText(previous.mentions[0]).length).trim():undefined}:{};
    socket.send(JSON.stringify({type,data,ticket,...meta}));
  }
  function checkSelection(){if(dictation && !dictation.valid())cancel();}
  function layout(){
    if(!navigating && selectedTopicId!==destination)cancel();
  }
  function showChoices(edit?:Composition){
    options=edit;
    events.choose(edit);
  }
  function choose(list:Composition,index:number){
    // React may still display a previous list until the commit state renders.
    if(ended||list!==options)return;
    update({preview:undefined});
    showChoices();queue.clear();
    clearTimeout(flash);
    if(capturing){
      send("discard");
      // The tail of the interrupted utterance must not start another instruction.
      quietNeeded=context.sampleRate*.2;
    }
    paused=true;syncMic();reset();events.level?.(0);
    send("choose",String(index));
  }
  function action(type:"undo"|"forget"){
    if(ended||paused||!continuous)return;
    if(capturing){send("discard");quietNeeded=context.sampleRate*.2;}
    clearTimeout(flash);forget();reset();showChoices();queue.clear();
    paused=true;syncMic();
    if(type==="forget"){detach();update({preview:"",history:[],target:undefined});}
    send(type);
  }
  function cancel(){
    if(!ended)send("cancel");
    finish();
  }
  function commit(){
    if(options){showChoices();update({preview:undefined});}
    if(continuous)queue.clear();
    paused=true;syncMic();reset();events.level?.(0);
    if(continuous)send("reply",replyPost());
    send("commit");events.status(continuous?"理解中":"转写中");
  }
  // Detect sentence boundaries locally. Send no silent idle stream and never commit a partial muted phrase.
  function push(data:Float32Array){
    if(ended||released||muted||paused||!rate)return;
    if(!continuous && samples>context.sampleRate*55){release();return;}
    const level=microphoneLevel(data);
    if(quietNeeded>0){
      quietNeeded=level===0?quietNeeded-data.length:context.sampleRate*.2;
      return;
    }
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
    clearTimeout(expiry);
    expiry=window.setTimeout(()=>finish("听写超时"),12000);
    if(samples<context.sampleRate*.12){cancel();return;}
    commit();
  }
  function resume(text:string,hint="聆听中"){
    clearTimeout(flash);
    events.status(text||hint);
    if(text)voiceFeedback();
    flash=window.setTimeout(()=>{
      if(ended)return;
      paused=false;syncMic();events.silence(-1);
      if(text)flash=window.setTimeout(()=>{if(!paused)events.status(recall.preview?"已超时，请复制或丢弃":"聆听中");},4500);
      else events.status(hint);
    },text?500:0);
  }
  function connect(){
    const channel=openWorkbenchSocket(url);
    socket=channel;
    connectTimeout=window.setTimeout(()=>{if(!rate)finish("已断开");},12000);
    channel.onmessage=e=>{
      if(ended)return;
      const msg=JSON.parse(e.data);
      if(msg.seq!==undefined && msg.seq!==seq)return;
      if(msg.history)update({history:msg.history});
      if(msg.type==="ready"){
        clearTimeout(connectTimeout);
        rate=msg.rate;
        events.status(mic?(continuous?"聆听中":"听写中"):"请允许麦克风");
      }else if(dictation && msg.type==="partial"){
        dictation.preview(msg.text);
      }else if(dictation && msg.type==="transcript" && released){
        finish(dictation.insert(msg.text));
      }else if(continuous && msg.type==="forgotten"){
        detach();update({target:undefined});
        if(!paused)events.status(recall.preview?"已超时，请复制或丢弃":"聆听中");
      }else if(continuous && msg.type==="compose"){
        forget();
        if(!snapshot?.valid()){finish("页面或选区已改变，未写入");return;}
        const edit=msg.edit as Composition;
        batch=seq;
        update({preview:edit.choices.length>1?edit.body:undefined});
        if(edit.choices.length>1){
          queue.switchTo({label:"选择收件人"});
          showChoices(edit);resume("请选人");return;
        }
        showChoices();
        navigating=true;
        try{
          const plan=composeSteps(edit,previous,edits,snapshot.valid);
          queue.switchTo(...plan.steps,{label:"核实草稿",run:async()=>{
            navigating=false;
            destination=edit.choices[0].topicId;
            const manual=msg.manualOnly===true || manualDraft;
            previous=plan.result();
            manualDraft=manual && !!previous;
            update({target:edit.choices[0].name});
            const token=manual?undefined:arm(previous,msg.ticket);
            send("composed",destination,token);
            const hint=manual?"请核对正文后手动发送":token?"说「确认发送」或继续修改":edit.body?"请手动发送":"给 "+edit.choices[0].name+" 写消息 · 请继续说";
            queue.switchTo({label:hint});
            resume("",hint);
          }});
        }catch(error){finish((error as Error).message);}
      }else if(continuous && msg.type==="confirmed"){
        const pending=grant;
        forget();
        const editor=pending && msg.ticket===pending.ticket && paused && performance.now()<pending.until &&
          confirmable(pending.draft);
        if(!editor){finish("请手动发送");return;}
        // No send step exists until the matching ASR receipt arrives.
        queue.switchTo({label:"发送并核实",run:async()=>{
          finish();
          await editor.submit();
        }});
      }else if(msg.type==="stage"){
        clearTimeout(flash);
        events.status(msg.text);
      }else if(msg.type==="turn"){
        forget();
        if(msg.reset)detach();
        update({preview:msg.preview??undefined,target:msg.reset?undefined:recall.target});
        if(msg.text)resume(msg.text);
        else flash=window.setTimeout(()=>resume(""),1800);
      }else if(continuous && msg.type==="navigate"){
        detach();update({preview:undefined,target:undefined});
        switching?.controller.abort();
        const controller=new AbortController(),{requestId,topicId}=msg;
        switching={id:requestId,controller};
        const receipt=(ready:boolean)=>{
          if(controller.signal.aborted||ended||channel.readyState!==WebSocket.OPEN)return;
          switching=undefined;
          channel.send(JSON.stringify({type:"navigated",requestId,topicId,view:msg.view,ready}));
        };
        navigating=true;
        void openVoiceView(msg,controller.signal,events.link).then(ok=>{
          if(ok)destination=topicId;
          receipt(ok);
        },()=>receipt(false)).finally(()=>{navigating=false;});
      }else if(msg.type==="navigationExpired"&&switching?.id===msg.requestId){
        switching?.controller.abort();switching=undefined;
      }
      else if(msg.type==="silence")events.silence(msg.seconds);
      else if(msg.type==="card")finish("请更新工作台后使用语音拟稿");
      else if(msg.type==="end"){
        const failed=msg.outcome!=="executed"&&msg.outcome!=="cancelled";
        finish(msg.outcome==="quota_exhausted"?"额度已尽":msg.outcome==="cancelled"&&continuous?"已结束":msg.message);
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
      if(rate)events.status(continuous?"聆听中":"听写中");
    }catch{finish("无法使用麦克风，请检查浏览器权限");}
  }
  connect();
  window.addEventListener("ff:voice-stop",cancel);
  window.addEventListener("ff:voice-layout",layout);
  if(dictation){
    expiry=window.setTimeout(release,55000);
    document.addEventListener("selectionchange",checkSelection);
  }
  void capture();
  return {cancel,release,setMuted,choose,action,dictating:!!dictation};
}
