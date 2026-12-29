import { stopCurrentVoice, voiceLayoutChanged } from "../store/voiceActivity";
import {openWorkbenchSocket} from "./workbenchPage";
import {setVoiceCallActive,voiceFeedback} from "./notificationChime";

import {openMicrophone} from "./voiceMicrophone";
import {openVoiceView} from "./voiceViews";
import {selectedTopicId} from "../store/workbenchStore";

import {mentionText,type ChatDraft} from "../components/chat/chatDraft";
import {VoiceQueue,type StepStatus} from "./voiceQueue";
import {VoiceEdits} from "./voiceEdits";
import {scene,composeSteps,confirmable,insertDraftText,replyPost,startDictation,type Composition} from "./voiceEditor";

export type Mode="dictation"|"continuous";
export interface RecallState {missing?:boolean;preview?:string; expired?:boolean; history:{kind:string;result:string;time:number}[];undo:boolean;target?:string}
interface CallEvents {
  partial?:(text:string)=>void;
  memory?:(state:RecallState)=>void;
  microphone:(phase:"listening"|"released")=>void;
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

export function callVoice(mode:Mode,events:CallEvents,mobile=false){
  const continuous=mode==="continuous";
  const dictation=continuous?null:startDictation(mobile);
  const queue=new VoiceQueue(events.steps,finish);
  let destination=selectedTopicId;
  let previous:ChatDraft|undefined;
  let manualDraft=false;
  const edits=new VoiceEdits();
  let seq=0,revision=0,batch=0;
  let snapshot:ReturnType<typeof scene>|undefined;
  let recall:RecallState={history:[],undo:false};
  function update(info:Partial<RecallState>){
    const expired="expired" in info?info.expired:"preview" in info?false:recall.expired;
    recall={...recall,...info,expired,undo:edits.count>0};
    events.memory?.(recall);
  }
  function detach(){
    forget();edits.reset();revision=0;previous=undefined;manualDraft=false;showChoices();queue.clear();
  }
  let grant:{draft:ChatDraft;ticket:string;until:number;field:HTMLTextAreaElement}|undefined;
  let expiryHint=0;
  function forget(){
    if(grant)grant.field.removeEventListener("blur",invalidate);
    window.removeEventListener("blur",invalidate);
    grant=undefined;
    clearTimeout(expiryHint);
  }
  function arm(draft:ChatDraft|undefined,ticket?:string){
    if(!draft||!ticket)return;
    const editor=confirmable(draft);
    if(!editor)return;
    grant={draft,ticket,until:performance.now()+15000,field:editor.field};
    editor.field.addEventListener("blur",invalidate);
    window.addEventListener("blur",invalidate);
    expiryHint=window.setTimeout(()=>{
      forget();
      if(!ended&&!processing){queue.clear();events.status("请手动发送");}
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
  let ended=false,released=false,rate=0,samples=0,processing=false,authorizing=false;
  let preSamples=0,pendingCommit=false,preOverflow=false;
  const preReady:Float32Array[]=[];
  let listenersBound=false;
  let quiet=0,onset=0,capturing=false;
  let options:Composition|undefined;
  let quietNeeded=0;
  let atOnset:string|undefined;
  let heldResult:(()=>void)|undefined;
  let obsolete=0,submitting=false,queued=false,joined=0;
  // Invalidate locally first. Even a result already travelling back over the socket
  // must not arm a ticket or mutate an editor after the user has spoken again.
  function interrupt(merge:boolean){
    const extend=merge && processing && !navigating;
    heldResult=undefined;
    obsolete=seq;
    send("interrupt",extend?"merge":"reset");
    if(!extend)joined=0;
    clearTimeout(flash);forget();queue.clear();showChoices();
    switching?.controller.abort();switching=undefined;
    if(navigating){destination=selectedTopicId;navigating=false;}
    processing=false;
    events.status("");events.partial?.("");
  }
  const leading:Float32Array[]=[];
  let connectTimeout=0,muted=false;
  function syncMic(){
    mic?.getAudioTracks().forEach(track=>track.enabled=!muted);
  }
  function reset(){
    heldResult=undefined;
    quiet=onset=samples=0;capturing=false;leading.length=0;
  }
  function setMuted(value:boolean){
    if(ended)return;
    muted=value;
    if(muted){
      if(!submitting)interrupt(false);
      else if(capturing||queued)send("discard");
      queued=false;joined=0;
      reset();events.level?.(0);events.partial?.("");events.status("");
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
    releaseStop();
    releaseLayout();
    if(dictation&&listenersBound){
      window.removeEventListener("blur",onDictationBlur);
      if(mobile)document.removeEventListener("focusin",checkSelection);
      dictation.field.removeEventListener("blur",checkSelection);
      dictation.field.removeEventListener("select",checkSelection);
      document.removeEventListener("selectionchange",checkSelection);
      listenersBound=false;
    }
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
  function checkSelection(){if(dictation && !dictation.valid())finish("草稿或光标已变更，未插入");}
  function invalidate(){
    if(ended||submitting)return;
    if(!continuous||!rate){cancel();return;}
    if(!processing&&!capturing&&!navigating&&!options&&!previous&&!grant&&!recall.preview&&destination===selectedTopicId)return;
    if(processing||navigating)interrupt(false);
    if(capturing)send("discard");
    reset();detach();atOnset=undefined;joined=0;
    destination=selectedTopicId;
    update({preview:undefined,target:undefined,history:[]});
    const field=document.querySelector<HTMLTextAreaElement>("#group-chat-input");
    if(socket?.readyState===WebSocket.OPEN)
      socket.send(JSON.stringify({type:"changed",topic:destination,empty:field?.value===""}));
  }
  function layout(){
    if(!navigating && selectedTopicId!==destination)invalidate();
  }
  function showChoices(edit?:Composition){
    options=edit;
    events.choose(edit);
  }
  function choose(list:Composition,index:number){
    // React may still display a previous list until the commit state renders.
    if(ended||muted||list!==options)return;
    update({preview:undefined});
    showChoices();queue.clear();
    clearTimeout(flash);
    if(capturing){
      send("discard");
      // The tail of the interrupted utterance must not start another instruction.
      quietNeeded=context.sampleRate*.2;
    }
    processing=true;events.partial?.("");reset();events.level?.(0);
    send("choose",String(index));
  }
  function action(type:"undo"|"forget"){
    if(ended||muted||processing||!continuous)return;
    if(capturing){send("discard");quietNeeded=context.sampleRate*.2;}
    clearTimeout(flash);forget();reset();showChoices();queue.clear();
    processing=true;events.partial?.("");
    if(type==="forget"){detach();update({preview:"",history:[],target:undefined});}
    send(type);
  }
  function cancel(){
    if(!ended)send("cancel");
    finish(dictation?"已取消听写":"");
  }
  function commit(){
    if(options){showChoices();update({preview:undefined});}
    if(submitting){queued=true;return;}
    if(continuous)queue.clear();
    queued=false;
    joined+=samples;
    processing=true;reset();events.level?.(0);
    if(continuous)send("reply",replyPost());
    send("commit");events.status(continuous?"理解中":"转写中");
  }
  // Detect sentence boundaries locally. Send no silent idle stream and never commit a partial muted phrase.
  function push(data:Float32Array){
    if(ended||released||muted)return;
    if(!continuous&&!rate){
      const level=microphoneLevel(data);
      events.level?.(level);
      if(preSamples+data.length>context.sampleRate*12){
        preOverflow=true;
        preReady.length=0;preSamples=0;
        finish("连接过慢，请重新按住说话");
        return;
      }
      preReady.push(data.slice());
      preSamples+=data.length;
      return;
    }
    if(!rate)return;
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
      if(!onset&&level>.22)atOnset=grant?.ticket;
      onset=level>.22?onset+data.length:0;
      if(!onset&&heldResult){
        const release=heldResult;
        heldResult=undefined;
        release();
      }
      if(onset<context.sampleRate*.10)return;
      if(processing&&!submitting)interrupt(true);
      if(!submitting){clearTimeout(flash);events.status("");}
      if(!queued)send("listen",undefined,atOnset);
      capturing=true;
      for(const chunk of leading)append(chunk);
      leading.length=0;
      return;
    }
    if(continuous && samples+joined>=context.sampleRate*25){
      if(submitting){finish("语音过长，请核对草稿");return;}
      interrupt(false);reset();quietNeeded=context.sampleRate*.2;
      events.status("请分段重说");return;
    }
    append(data);
    quiet=level===0?quiet+data.length:0;
    if(continuous && quiet>context.sampleRate*0.75){
      if(submitting){queued=true;capturing=false;quiet=onset=0;}
      else commit();
    }
  }
  function append(data:Float32Array){
    samples+=data.length;
    send("audio",pcm(data,context.sampleRate/rate));
  }
  function flushPreReady(){
    if(!rate||!preReady.length)return;
    const chunks=preReady.splice(0);
    preSamples=0;
    for(const chunk of chunks)append(chunk);
  }
  function release(){
    if(continuous||released||ended)return;
    released=true;stopMic();events.microphone("released");
    clearTimeout(expiry);
    expiry=window.setTimeout(()=>finish("听写超时"),12000);
    if(authorizing)return;
    if(preOverflow){finish("连接过慢，请重新按住说话");return;}
    if(!rate){
      if(preSamples<context.sampleRate*.12){finish("按住时间太短");return;}
      pendingCommit=true;
      return;
    }
    flushPreReady();
    if(samples<context.sampleRate*.12){finish("按住时间太短");return;}
    commit();
  }
  function dismissPreview(insert:boolean){
    if(ended||!continuous||!recall.preview)return;
    if(processing){events.status("请等待本轮结束");return;}
    if(insert&&!insertDraftText(recall.preview)){events.status("请先打开群聊输入框");return;}
    if(capturing){send("discard");quietNeeded=context.sampleRate*.2;}
    clearTimeout(flash);reset();detach();joined=batch=0;atOnset=undefined;
    events.partial?.("");
    update({preview:undefined,target:undefined});
    send("dismissPreview",insert?"insert":"discard");
    events.status(insert?"已填入输入框":"已丢弃待补正文");
  }
  function resume(text:string,hint=""){
    clearTimeout(flash);
    processing=false;joined=0;events.partial?.("");
    events.status(text||hint);
    if(text)voiceFeedback();
    events.silence(-1);
    if(text)flash=window.setTimeout(()=>{if(!processing)events.status(recall.preview?(recall.expired?"已超时，正文已保留":"待补收件人"):"");},4500);
  }
  function connect(){
    const channel=openWorkbenchSocket(url);
    socket=channel;
    connectTimeout=window.setTimeout(()=>{if(!rate)finish("已断开");},12000);
    const receive=(e:MessageEvent)=>{
      if(ended)return;
      const msg=JSON.parse(e.data);
      if(continuous && msg.type==="partial"){
        if(!muted&&capturing&&msg.seq===seq+1)events.partial?.(msg.text);
        return;
      }
      if(msg.seq!==undefined && (msg.seq!==seq||msg.seq<=obsolete))return;
      if(continuous && muted && msg.type!=="end" && msg.type!=="ready")return;
      if(msg.type==="compose"||msg.type==="turn"||msg.type==="confirmed"){
        joined=0;events.partial?.("");
      }
      // Don't apply a result while deciding whether a sound is a click or speech.
      // There is at most one outstanding action. Retire this slot on real speech.
      if(continuous&&processing&&!capturing&&onset>0&&["compose","turn","navigate","confirmed"].includes(msg.type)){
        heldResult=()=>receive(e);
        return;
      }
      if(msg.history||msg.missing!==undefined)
        update({history:msg.history??recall.history,missing:msg.missing??recall.missing});
      if(msg.type==="ready"){
        clearTimeout(connectTimeout);
        rate=msg.rate;
        if(dictation){
          flushPreReady();
          if(pendingCommit){
            pendingCommit=false;
            if(samples<context.sampleRate*.12){finish("按住时间太短");return;}
            commit();
            return;
          }
        }
        if(node&&!released)events.microphone("listening");
        else if(authorizing)events.status("请允许麦克风");
      }else if(dictation && msg.type==="partial"){
        dictation.preview(msg.text);
      }else if(dictation && msg.type==="transcript"){
        if(!released||!processing||typeof msg.text!=="string"||!msg.text.trim()){
          finish("未收到完整听写，请重试");return;
        }
        finish(dictation.insert(msg.text));
      }else if(continuous && msg.type==="forgotten"){
        detach();update({target:undefined,expired:!!recall.preview});
        if(!processing)events.status(recall.preview?"已超时，正文已保留，可填入或复制":"");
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
        const editor=pending && msg.ticket===pending.ticket && processing && performance.now()<pending.until &&
          confirmable(pending.draft);
        if(!editor){finish("请手动发送");return;}
        // No send step exists until the matching ASR receipt arrives.
        queue.switchTo({label:"发送并核实",run:async()=>{
          submitting=true;
          const sent=await editor.submit(msg.opId);
          if(!ended)send("submitted",msg.opId);
          submitting=false;
          if(ended)return;
          if(!sent){finish("未确认入列，请核对草稿");return;}
          detach();batch=0;snapshot=undefined;
          update({preview:undefined,target:undefined});
          resume("");
          if(queued&&!capturing)commit();
        }});
      }else if(msg.type==="stage"||msg.type==="delta"){
        clearTimeout(flash);
        if(!capturing)events.partial?.("");
        events.status(msg.text);
      }else if(msg.type==="turn"){
        forget();
        if(msg.reset)detach();
        update({preview:msg.preview??undefined,expired:!!msg.expired,target:msg.reset?undefined:recall.target});
        const label=msg.text;
        if(label){
          resume(label);
          if(msg.display)requestAnimationFrame(()=>{
            const panel=document.querySelector(".voice-stack");
            if(!ended&&!document.hidden&&!muted&&panel?.getClientRects().length&&panel.textContent?.includes(label))
              send("display",msg.display);
          });
        }
        else {
          processing=false;
          flash=window.setTimeout(()=>resume(""),1800);
        }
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
          if(ok&&!controller.signal.aborted)destination=topicId;
          receipt(ok);
        },()=>receipt(false)).finally(()=>{if(!controller.signal.aborted)navigating=false;});
      }else if(msg.type==="navigationExpired"&&switching?.id===msg.requestId){
        switching?.controller.abort();switching=undefined;
      }
      else if(msg.type==="silence")events.silence(msg.seconds);
      else if(msg.type==="card")finish("请更新工作台后使用语音拟稿");
      else if(msg.type==="end"){
        if(dictation&&msg.outcome==="executed"){finish("未收到完整听写，请重试");return;}
        const failed=msg.outcome!=="executed"&&msg.outcome!=="cancelled";
        finish(msg.outcome==="quota_exhausted"?"额度已尽":msg.outcome==="cancelled"&&continuous?"已结束":msg.message);
        if(failed)voiceFeedback();
      }
    };
    channel.onmessage=receive;
    channel.onclose=channel.onerror=()=>{
      if(!ended){finish("已断开");voiceFeedback();}
    };
  }
  function bindDictationGuards(){
    if(!dictation||listenersBound||ended)return;
    listenersBound=true;
    window.addEventListener("blur",onDictationBlur);
    expiry=window.setTimeout(release,55000);
    if(mobile)document.addEventListener("focusin",checkSelection);
    dictation.field.addEventListener("blur",checkSelection);
    dictation.field.addEventListener("select",checkSelection);
    document.addEventListener("selectionchange",checkSelection);
  }
  function onDictationBlur(){
    if(!authorizing)cancel();
  }
  async function capture(){
    // Start getUserMedia synchronously inside the pointer gesture and bind its lifetime
    // independently of AudioContext.resume() so stopMic()/cancel() always releases tracks immediately.
    const beganAt=Date.now();
    authorizing=true;
    const streamTask=openMicrophone();
    streamTask.then(stream=>{
      authorizing=false;
      if(ended||released){
        stream.getTracks().forEach(t=>t.stop());
        if(!ended&&released)finish(Date.now()-beganAt>250?"已允许麦克风，请重新按住说话":"按住时间太短");
        return;
      }
      mic=stream;syncMic();
      mic.getTracks().forEach(t=>t.onended=cancel);
    },()=>{authorizing=false;});
    try{
      const [stream]=await Promise.all([streamTask,context.resume()]);
      if(ended||released||mic!==stream){stream.getTracks().forEach(t=>t.stop());return;}
      const source=context.createMediaStreamSource(stream);
      node=context.createScriptProcessor(2048,1,1);
      node.onaudioprocess=e=>push(e.inputBuffer.getChannelData(0));
      source.connect(node);node.connect(context.destination);
      bindDictationGuards();
      if(rate){events.status("");events.microphone("listening");}
    }catch{
      authorizing=false;
      finish("无法使用麦克风，请检查浏览器权限");
    }
  }
  const releaseStop=stopCurrentVoice.bind(()=>{
    if(ended)return false;
    invalidate();
    return true;
  });
  const releaseLayout=voiceLayoutChanged.subscribe(layout);
  try{connect();}catch(error){finish();throw error;}
  void capture();
  return {cancel,release,setMuted,choose,action,dismissPreview,authorizing:()=>authorizing,dictating:!!dictation};
}
