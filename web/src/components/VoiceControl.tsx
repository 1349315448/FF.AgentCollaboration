import {useEffect,useLayoutEffect,useRef,useState,type ReactNode} from "react";
import {createPortal} from "react-dom";
import {request} from "../services/api";
import {pageId,fullControlWorkbench} from "../services/workbenchPage";
import type {StepStatus} from "../services/voiceQueue";
import {callVoice,type RecallState} from "../services/voiceSession";
import type {Composition} from "../services/voiceEditor";
import {VoiceHold} from "./VoiceHold";
import {useMobileViewport} from "../services/mobileViewport";
import "../styles/voiceControl.css";

interface Options {enabled:boolean;dictationEnabled:boolean;addressAs?:string}
function api<T>(route:string,body?:unknown){
  return request<T>("/voice/"+route,{method:body?"POST":"GET",headers:{"X-FF-View":pageId},body});
}
// A modal makes everything outside it inert, even a popover in the top layer.
function VoiceIsland({children,kind}:{children:ReactNode;kind:string}){
  const [host,setHost]=useState<Element>(document.body);
  const ref=useRef<HTMLElement>(null);
  const [chat,setChat]=useState<HTMLElement|null>(null);
  useLayoutEffect(()=>{
    function sync(){
      const modal=Array.from(document.querySelectorAll("dialog:modal")).at(-1);
      setHost(modal??document.body);
      // A cross-project step can replace the panel while the voice island stays mounted.
      setChat(document.getElementById("group-chat"));
    }
    const observer=new MutationObserver(sync);
    observer.observe(document.body,{subtree:true,attributes:true,attributeFilter:["open"],childList:true});
    sync();
    return ()=>observer.disconnect();
  },[]);
  useLayoutEffect(()=>{
    const el=ref.current;
    if(!el)return;
    el.showPopover?.();
    return ()=>{if(el.isConnected)el.hidePopover?.();};
  },[host]);
  useLayoutEffect(()=>{
    const el=ref.current;
    if(!el)return;
    const root=document.documentElement;
    const measure=()=>{
      root.style.setProperty("--mobile-voice-height",(el.offsetHeight+6)+"px");
      const panel=chat?.getBoundingClientRect(),island=el.getBoundingClientRect();
      root.toggleAttribute("data-voice-over-chat",!!panel && island.left<panel.right && island.right>panel.left);
    };
    const observer=new ResizeObserver(measure);
    observer.observe(el);
    if(chat)observer.observe(chat);
    observer.observe(root);
    measure();
    return ()=>{
      observer.disconnect();
      root.style.removeProperty("--mobile-voice-height");
      root.removeAttribute("data-voice-over-chat");
    };
  },[host,chat]);
  return createPortal(<aside className="voice-island" data-state={kind} ref={ref}
    popover="manual" aria-live="polite" aria-label="语音助手">{children}</aside>,host);
}

function Wave(){
  return <span className="voice-wave" aria-hidden="true"><i/><i/><i/><i/><i/></span>;
}

export function VoiceControl({settings}:{settings:boolean}){
  const mobile=useMobileViewport();
  const [partial,subtitle]=useState("");
  const [input,setInput]=useState(false);
  const [enabled,enable]=useState(false),[muted,mute]=useState(false);
  const [link,offer]=useState("");
  const [steps,setSteps]=useState<StepStatus[]>([]),[expanded,expand]=useState(false);
  const [memory,remember]=useState<RecallState>();
  const [choices,choose]=useState<Composition>();
  const [notice,note]=useState(""),[status,label]=useState("");
  const [left,count]=useState(-1);
  const [slot,setSlot]=useState<HTMLElement|null>(null);
  const call=useRef<ReturnType<typeof callVoice>|null>(null);
  const meter=useRef<HTMLSpanElement>(null);
  function level(value:number){
    const el=call.current?.dictating&&mobile?document.querySelector<HTMLElement>(".hold-wave"):meter.current;
    if(!el)return;
    el.dataset.sound=String(value>0);
    el.style.setProperty("--volume",String(value));
  }
  function stop(){
    if(!memory?.preview||window.confirm("未落稿文字将丢弃。结束指令吗？"))call.current?.cancel();
  }
  function done(text:string){
    call.current=null;subtitle("");remember(undefined);expand(false);label("");note(text);
    if(text==="额度已尽"){enable(false);setInput(false);}
  }
  function begin(dictate=false){
    if(call.current||!(dictate?input:enabled)||document.hidden||settings)return;
    count(-1);mute(false);note("");offer("");label("连接中");
    try{call.current=callVoice(dictate?"dictation":"continuous",{end:done,partial:subtitle,memory:remember,status:label,level,silence:count,link:offer,choose,steps:labels=>{setSteps(labels);if(!labels.length)expand(false);}});
      return call.current;
    }
    catch(e){done((e as Error).message||"此浏览器不支持语音通话");}
  }
  useEffect(()=>{
    if(!link)return;
    const clear=setTimeout(()=>offer(""),15000);
    return ()=>clearTimeout(clear);
  },[link]);
  useEffect(()=>{
    if(!notice)return;
    const timer=setTimeout(()=>note(""),4500);
    return ()=>clearTimeout(timer);
  },[notice]);
  useEffect(()=>{
    function layout(){setSlot(document.getElementById("voice-tools-slot"));}
    layout();
    window.addEventListener("ff:voice-layout",layout);
    return ()=>window.removeEventListener("ff:voice-layout",layout);
  },[]);
  useEffect(()=>{
    if(!fullControlWorkbench)return;
    let seq=0;
    function close(){offer("");call.current?.cancel();choose(undefined);}
    function changed(){close();refresh();}
    function visibility(){if(document.hidden)close();else refresh();}
    function refresh(){
      if(locked)return;
      const version=++seq;
      if(!pageId||document.getElementById("connection")?.dataset.state!=="online"){
        close();enable(false);setInput(false);return;
      }
      void api<Options>("availability").then(data=>{
        if(version!==seq)return;
        if(!(call.current?.dictating?data.dictationEnabled:data.enabled))close();
        setInput(data.dictationEnabled);
        enable(data.enabled);
      }).catch(()=>{if(version===seq){enable(false);setInput(false);close();}});
    }
    const el=document.getElementById("connection");
    let online=el?.dataset.state==="online";
    const observer=new MutationObserver(()=>{
      const next=el?.dataset.state==="online";
      if(next!==online){online=next;refresh();}
    });
    let locked=false;
    function lock(){locked=true;seq++;enable(false);setInput(false);close();}
    function unlock(){if(locked){locked=false;refresh();}}
    window.addEventListener("ff:page-retired",lock);
    // main.tsx unmounts the workbench synchronously in its bubble listener.
    window.addEventListener("ff:privacy-locked",lock,true);
    window.addEventListener("ff:privacy-unlocked",unlock);
    if(el)observer.observe(el,{attributes:true,attributeFilter:["data-state"]});
    refresh();
    window.addEventListener("ff:voice-settings",changed);
    document.addEventListener("visibilitychange",visibility);
    window.addEventListener("pagehide",close,true);
    window.addEventListener("offline",close);
    return ()=>{
      seq++;call.current?.cancel();observer.disconnect();
      window.removeEventListener("ff:page-retired",lock);
      window.removeEventListener("ff:privacy-locked",lock,true);
      window.removeEventListener("ff:privacy-unlocked",unlock);
      window.removeEventListener("ff:voice-settings",changed);
      document.removeEventListener("visibilitychange",visibility);
      window.removeEventListener("pagehide",close,true);
      window.removeEventListener("offline",close);
    };
  },[]);
  useEffect(()=>{
    function key(e:KeyboardEvent){
      if(e.key==="Escape"&&call.current){
        e.preventDefault();e.stopPropagation();
        call.current.cancel();
        return;
      }
      if(e.repeat||e.defaultPrevented||!enabled||settings||e.code!=="Space"||e.ctrlKey||e.metaKey||
        document.querySelector("dialog[open]"))return;
      if(call.current?.dictating||(e.target as Element)?.closest?.("#open-settings,.voice-toggle"))return;
      if(!e.altKey&&(e.target as Element)?.closest?.("input,textarea,select,button,[contenteditable],.xterm"))return;
      e.preventDefault();
      if(call.current)stop();else begin();
    }
    window.addEventListener("keydown",key,true);
    return ()=>window.removeEventListener("keydown",key,true);
  });
  const manual=!!link;
  const dictating=call.current?.dictating;
  const assistant=slot?.closest(".chat-compose-box")?.querySelector("#assistant-slot");
  const surface=slot?.closest(".chat-compose-box")?.querySelector("#voice-surface");
  const [head,next]=steps;
  const state=choices||expanded||memory?.preview?"choices":notice||manual&&!status?"notice":head?"queue":muted?"muted":status.length>7?"result":"listening";
  const caption=muted?"已静音":head?.label??status;
  const listening=caption==="聆听中"||!!head&&!head.running;
  const pending=!expanded && head?.running && next ? "待执行 "+next.label : "";
  return <>
    {mobile&&assistant&&dictating&&createPortal(<span className="voice-inline-status" role="status">{status}</span>,assistant)}
    {enabled&&assistant&&createPortal(<>
      {mobile&&status&&!dictating&&(partial||listening||muted)&&<span className="assistant-bubble" title={partial||(muted?"已静音":"正在聆听")}><Wave/>
        <span>{partial||(muted?"已静音":"正在聆听")}</span></span>}
      <button type="button" className="voice-command" disabled={!!dictating}
      aria-pressed={!!status&&!dictating} aria-label="语音助手" title={status?"结束语音助手":"连续语音助手 · Space"}
      onMouseDown={e=>e.preventDefault()} onClick={()=>call.current?stop():begin()}><Wave/>{!mobile&&"助手"}</button></>,assistant)}
    {input&&slot&&createPortal(<VoiceHold mode={mobile?"append":"desktop"} begin={()=>begin(true)}
      disabled={!!status&&!dictating}/>,slot)}
    {input&&mobile&&surface&&createPortal(<VoiceHold mode="surface" begin={()=>begin(true)}
      disabled={!!status&&!dictating}/>,surface)}
    {!(mobile&&dictating)&&(notice||status||manual)&&<VoiceIsland kind={state}>
      {!mobile&&partial&&<span className="voice-caption">{partial}</span>}
      {manual&&<a className="voice-link" href={link} target="_blank" rel="noopener noreferrer" onClick={()=>offer("")}>打开链接</a>}
      {!choices&&memory?.preview&&<div className="voice-options voice-preview">
        <strong>未落稿 · 结束前请复制</strong>
        <div>{memory.preview}</div>
        <button type="button" onClick={async()=>{
          try{await navigator.clipboard.writeText(memory.preview!);label("已复制");}
          catch{label("请选中原文复制");}
        }}>复制</button>
        <button type="button" onClick={()=>call.current?.action("forget")}>丢弃</button>
      </div>}
      {choices&&<div className="voice-options" role="group" aria-label="选择收件人">
        <strong>请选择收件人</strong>
        {choices.body&&<div>{choices.body}</div>}
        {choices.choices.map((r,i)=><button type="button" key={r.topicId+":"+r.id}
          onClick={()=>call.current?.choose(choices,i+1)}>{i+1} · {r.project} / {r.topic} / @{r.name}{r.node&&" · 外协 "+r.node}</button>)}
      </div>}
      {expanded&&<div className="voice-options voice-plan">
        {steps.map(({label,running},i)=><div key={i} data-running={running}>{i+1} · {label}</div>)}
        {memory?.target&&<small>当前收件人 · @{memory.target}</small>}
        {memory?.history.map((item,i)=><small key={i}>{new Date(item.time*1000).toLocaleTimeString()} · {item.kind} · {item.result}</small>)}
        {memory?.undo&&<button type="button" onMouseDown={e=>e.preventDefault()} onClick={()=>call.current?.action("undo")}>撤销</button>}
        <button type="button" onMouseDown={e=>e.preventDefault()} onClick={()=>call.current?.action("forget")}>清除本次记忆</button>
        <button type="button" onMouseDown={e=>e.preventDefault()} onClick={stop}>移除待办并结束指令</button>
      </div>}
      {manual&&!status?null:notice?<span className="voice-notice" title={notice}>{notice}</span>:<>
        <button type="button" className="voice-body" onMouseDown={e=>e.preventDefault()} disabled={dictating} aria-label={dictating?"语音输入":muted?"取消静音":"静音"} aria-pressed={muted}
          title={dictating?"松开转写":muted?"取消静音":"静音"} onClick={()=>{call.current?.setMuted(!muted);mute(!muted);}}>
          <span ref={meter} className="voice-wave voice-meter" aria-hidden="true"><i/><i/><i/><i/><i/></span>
          <span className="voice-state" data-running={!!head?.running}>
            <span className="voice-current" title={head?.label}>
              {pending && muted ? head.label+" · 已静音" : caption}{left>=0&&" · "+left+"s 后挂断"}
            </span>
            {pending&&<span className="voice-pending" title={pending}>{pending}</span>}
          </span>
        </button>
        {(steps.length>0||!!memory?.history.length||!!memory?.preview||!!memory?.target)&&<button className="voice-steps" type="button" aria-label="指令步骤" aria-expanded={expanded}
          onMouseDown={e=>e.preventDefault()} onClick={()=>expand(!expanded)}>{expanded?"⌃":"⌄"}</button>}
        <button type="button" aria-label={dictating?"取消听写":"挂断"} title={dictating?"取消听写":"挂断"} className="voice-end" onClick={stop}>
          <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" aria-hidden="true">
            <path d="M7 7l10 10M17 7 7 17"/>
          </svg>
        </button>
      </>}
    </VoiceIsland>}
  </>;
}
