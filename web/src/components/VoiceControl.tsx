import { voiceLayoutChanged, voiceSettingsChanged } from "../store/voiceActivity";
import {useEffect,useLayoutEffect,useRef,useState,type ReactNode} from "react";
import {createPortal} from "react-dom";
import {request} from "../services/api";
import { pageId,fullControlWorkbench, onPageRetired, beforePrivacyLock, onPrivacyUnlocked } from "../services/workbenchPage";
import type {StepStatus} from "../services/voiceQueue";
import {callVoice,type RecallState} from "../services/voiceSession";
import type {Composition} from "../services/voiceEditor";
import {selectedTopicId} from "../store/workbenchStore";
import {VoiceHold} from "./VoiceHold";
import {useMobileViewport} from "../services/mobileViewport";
import "../styles/voiceControl.css";

interface Options {enabled:boolean;dictationEnabled:boolean;addressAs?:string}
function api<T>(route:string,body?:unknown){
  return request<T>("/voice/"+route,{method:body?"POST":"GET",headers:{"X-FF-View":pageId},body});
}
// A modal makes everything outside it inert, even a popover in the top layer.
function VoiceIsland({children}:{children:ReactNode}){
  const [host,setHost]=useState<Element>(document.body);
  const ref=useRef<HTMLElement>(null);
  useLayoutEffect(()=>{
    const el=ref.current;
    if(!el)return;
    const root=document.documentElement,viewport=window.visualViewport;
    el.showPopover?.();
    const targets=".workbench-head,.global-island,.chat-header-title,.chat-header-actions,.inspector-header,dialog:modal .dialog-header";
    let bars:Element[]=[];
    const afterMotion=(event:Event)=>{if(event.target instanceof Element&&event.target.matches(".global-island,dialog"))place();};
    function place(){
      if(!el)return;
      const offset=Math.max(0,viewport?.offsetTop??0);
      // Allow the widest feedback row up front, so a transcript cannot move the hang-up target.
      const center=innerWidth/2,half=Math.min(210,center-12);
      let y=offset+6;
      for(const bar of bars){
        const rect=bar.getBoundingClientRect();
        if(!rect.height||rect.right<=center-half-4||rect.left>=center+half+4)continue;
        if(rect.top<=y+42||bar.matches(".global-island"))y=Math.max(y,rect.bottom+6);
      }
      el.style.setProperty("--voice-top",Math.ceil(y)+"px");
      el.style.setProperty("--voice-limit",Math.floor(offset+(viewport?.height??innerHeight))+"px");
      root.style.setProperty("--voice-bottom",Math.ceil(el.getBoundingClientRect().bottom+6)+"px");
    }
    const sizes=new ResizeObserver(place);
    const watch=()=>{
      const modal=Array.from(document.querySelectorAll("dialog:modal")).at(-1);
      setHost(modal??document.body);
      const next=Array.from(document.querySelectorAll(targets));
      if(next.length===bars.length&&next.every((node,i)=>node===bars[i]))return;
      sizes.disconnect();
      bars=next;
      sizes.observe(el);
      for(const bar of bars)sizes.observe(bar);
      place();
    };
    const observer=new MutationObserver(changes=>{
      if(changes.some(change=>change.type==="attributes"||(!el.contains(change.target)&&
        [...change.addedNodes,...change.removedNodes].some(node=>node instanceof Element&&
          (node.matches(targets)||node.querySelector(targets))))))watch();
    });
    observer.observe(document.body,{subtree:true,childList:true,attributes:true,attributeFilter:["open"]});
    window.addEventListener("resize",place);
    viewport?.addEventListener("resize",place);
    viewport?.addEventListener("scroll",place);
    document.addEventListener("animationend",afterMotion);
    document.addEventListener("transitionend",afterMotion);
    watch();
    return ()=>{
      sizes.disconnect();observer.disconnect();
      window.removeEventListener("resize",place);
      viewport?.removeEventListener("resize",place);
      viewport?.removeEventListener("scroll",place);
      document.removeEventListener("animationend",afterMotion);
      document.removeEventListener("transitionend",afterMotion);
      root.style.removeProperty("--voice-bottom");
      if(el.isConnected)el.hidePopover?.();
    };
  },[host]);
  return createPortal(<aside className="voice-stack" ref={ref} popover="manual" aria-label="语音助手">{children}</aside>,host);
}

function Wave(){
  return <span className="voice-wave" aria-hidden="true"><i/><i/><i/><i/><i/></span>;
}

export function VoiceControl({settings}:{settings:boolean}){
  const mobile=useMobileViewport();
  const [phase,setPhase]=useState<"idle"|"connecting"|"listening"|"released">("idle");
  const [partial,subtitle]=useState("");
  const [input,setInput]=useState(false);
  const [enabled,enable]=useState(false),[muted,mute]=useState(false);
  const [link,offer]=useState("");
  const [steps,setSteps]=useState<StepStatus[]>([]),[expanded,expand]=useState(false);
  const [memory,remember]=useState<RecallState>();
  const [copied,setCopied]=useState(false);
  const [choices,choose]=useState<Composition>();
  const [notice,note]=useState(""),[status,label]=useState("");
  const [left,count]=useState(-1);
  const [slot,setSlot]=useState<HTMLElement|null>(null);
  const call=useRef<ReturnType<typeof callVoice>|null>(null);
  const meter=useRef<HTMLSpanElement>(null);
  const panel=useRef<HTMLDivElement>(null);
  // A scrolled reply must not hide the next decision. Partial captions never reset the selection.
  useLayoutEffect(()=>{
    if(panel.current&&(choices||memory?.preview))panel.current.scrollTop=0;
  },[choices,memory?.preview]);
  function level(value:number){
    const el=call.current?.dictating&&mobile?document.querySelector<HTMLElement>(".hold-wave"):meter.current;
    if(!el)return;
    el.dataset.sound=String(value>0);
    el.style.setProperty("--volume",String(value));
  }
  function stop(){
    if(!memory?.preview||copied||window.confirm("待处理文字将丢弃。结束指令吗？"))call.current?.cancel();
  }
  useEffect(()=>{setCopied(false);},[memory?.preview]);
  function clearDetails(){
    subtitle("");remember(undefined);expand(false);choose(undefined);label("");count(-1);setSteps([]);setCopied(false);
  }
  function done(text:string){
    call.current=null;setPhase("idle");clearDetails();note(text);
    if(text==="额度已尽"){enable(false);setInput(false);}
  }
  function begin(dictate=false){
    if(call.current||!(dictate?input:enabled)||document.hidden||settings)return;
    clearDetails();mute(false);note("");offer("");setPhase("connecting");
    try{call.current=callVoice(dictate?"dictation":"continuous",{end:done,microphone:setPhase,partial:subtitle,memory:remember,status:label,level,silence:count,link:offer,choose,steps:labels=>{setSteps(labels);if(!labels.length)expand(false);}},mobile);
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
    let topic=selectedTopicId;
    function layout(){
      setSlot(document.getElementById("voice-tools-slot"));
      if(topic!==selectedTopicId){
        topic=selectedTopicId;
        clearDetails();offer("");note("");
      }
    }
    layout();
    return voiceLayoutChanged.subscribe(layout);
  },[]);
  useEffect(()=>{
    if(!fullControlWorkbench)return;
    let seq=0;
    function close(){call.current?.cancel();clearDetails();offer("");note("");}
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
    const releaseOnPageRetired=onPageRetired(lock);
    // Release the microphone before main.tsx synchronously unmounts the workbench.
    const releaseBeforePrivacyLock=beforePrivacyLock(lock);
    const releaseOnPrivacyUnlocked=onPrivacyUnlocked(unlock);
    if(el)observer.observe(el,{attributes:true,attributeFilter:["data-state"]});
    refresh();
    const releaseSettings=voiceSettingsChanged.subscribe(changed);
    document.addEventListener("visibilitychange",visibility);
    window.addEventListener("pagehide",close,true);
    window.addEventListener("offline",close);
    return ()=>{
      seq++;call.current?.cancel();observer.disconnect();
      releaseOnPageRetired();
      releaseBeforePrivacyLock();
      releaseOnPrivacyUnlocked();
      releaseSettings();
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
      if(e.repeat||e.defaultPrevented||!enabled||mobile||settings||e.code!=="Space"||e.ctrlKey||e.metaKey||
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
  const assistant=slot?.closest(".chat-composer")?.querySelector("#assistant-slot");
  const [head,next]=steps;
  const active=phase!=="idle";
  const kind=muted?"muted":phase;
  const microphone=muted?"已静音":phase==="connecting"?"连接中":phase==="released"?"已停麦":dictating?"听写中":"聆听中";
  const pending=!expanded && head?.running && next ? "待执行 "+next.label : "";
  const history=!!(memory?.history.length||memory?.missing||memory?.target||memory?.undo);
  const hasSteps=!!(steps.length||history||memory?.preview);
  const current=head?.label||status;
  const fallback=expanded||memory?.expired;
  const detail=choices||memory?.preview||partial||current||left>=0||manual||notice||expanded;
  const toggle=()=>expand(!expanded);
  return <>
    {!mobile&&enabled&&assistant&&createPortal(<>
      <button type="button" className="voice-command" disabled={!!dictating}
      aria-pressed={active&&!dictating} aria-label="语音助手" title={active?"结束语音助手":"连续语音助手 · Space"}
      onMouseDown={e=>e.preventDefault()} onClick={()=>call.current?stop():begin()}><Wave/>助手</button>
      {active&&history&&!detail&&<button className="voice-recall" type="button" aria-label="指令步骤" title="指令历史与撤销"
        onMouseDown={e=>e.preventDefault()} onClick={toggle}>
        <svg viewBox="0 0 24 24" width="16" height="16" fill="none" stroke="currentColor" strokeWidth="1.7" aria-hidden="true">
          <path d="M3 4v6h6M3 10a9 9 0 1 1 1 7M12 7v5l4 2"/>
        </svg>
      </button>}
    </>,assistant)}
    {mobile&&input&&assistant&&createPortal(<>
      {dictating&&<span className="voice-inline-status" role="status">{status||microphone}</span>}
      <VoiceHold active={!!dictating} mode="mic" begin={()=>begin(true)} disabled={active&&!dictating}/>
    </>,assistant)}
    {!mobile&&input&&slot&&createPortal(<VoiceHold active={!!dictating} mode="desktop" begin={()=>begin(true)}
      disabled={active&&!dictating}/>,slot)}
    {!(mobile&&dictating)&&(active||manual||notice)&&<VoiceIsland>
      {active&&<div className="voice-island" data-state={kind}>
        <button type="button" className="voice-body" onMouseDown={e=>e.preventDefault()} disabled={dictating}
          aria-label={dictating?"语音输入":muted?"取消静音":"静音"} aria-pressed={muted}
          title={dictating?"松开转写":muted?"取消静音":"静音"} onClick={()=>{call.current?.setMuted(!muted);mute(!muted);}}>
          <span ref={meter} className="voice-wave voice-meter" aria-hidden="true"><i/><i/><i/><i/><i/></span>
          <span className="voice-state">{microphone}</span>
        </button>
        <button type="button" aria-label={dictating?"取消听写":"挂断"} title={dictating?"取消听写":"挂断"} className="voice-end" onClick={stop}>
          <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" aria-hidden="true">
            <path d="M7 7l10 10M17 7 7 17"/>
          </svg>
        </button>
      </div>}
      {detail&&<div ref={panel} className="voice-panel" aria-label="语音反馈">
      {!choices&&memory?.preview&&<div className="voice-options voice-preview">
        <strong>{memory.expired?"已超时 · 正文已保留":"说出收件人，或说「改写」「取消」"}</strong>
        <div>{memory.preview}</div>
        {fallback&&<div className="voice-fallback">
          <button type="button" onMouseDown={e=>e.preventDefault()} onClick={()=>call.current?.dismissPreview(true)}>填入当前输入框</button>
          <button type="button" onClick={async()=>{
            const session=call.current,topic=selectedTopicId;
            const current=()=>session===call.current&&topic===selectedTopicId;
            try{await navigator.clipboard.writeText(memory.preview!);if(current()){setCopied(true);label("已复制");}}
            catch{if(current())label("请选中原文复制");}
          }}>复制</button>
          <button type="button" onClick={()=>call.current?.dismissPreview(false)}>丢弃</button>
        </div>}
      </div>}
      {choices&&<div className="voice-options" role="group" aria-label="选择收件人">
        <strong>请选择收件人</strong>
        {choices.body&&<div>{choices.body}</div>}
        {choices.choices.map((r,i)=><button type="button" key={r.topicId+":"+r.id}
          onClick={()=>call.current?.choose(choices,i+1)}>{i+1} · {r.project} / {r.topic} / @{r.name}{r.node&&" · 外协 "+r.node}</button>)}
      </div>}
      {expanded&&<div className="voice-options voice-plan">
        {steps.map(({label,running},i)=><div key={i} data-running={running}>{i+1} · {label}</div>)}
        {memory?.missing&&<small>部分语音没有终稿，无法复述原话</small>}
        {memory?.target&&<small>当前收件人 · @{memory.target}</small>}
        {memory?.history.map((item,i)=><small key={i}>{new Date(item.time*1000).toLocaleTimeString()} · {item.kind} · {item.result}</small>)}
        {memory?.undo&&<button type="button" onMouseDown={e=>e.preventDefault()} onClick={()=>call.current?.action("undo")}>撤销</button>}
        <button type="button" onMouseDown={e=>e.preventDefault()} onClick={()=>call.current?.action("forget")}>清除本次记忆</button>
        <button type="button" onMouseDown={e=>e.preventDefault()} onClick={stop}>移除待办并结束指令</button>
      </div>}
      {manual&&<a className="voice-link" href={link} target="_blank" rel="noopener noreferrer" onClick={()=>offer("")}>打开链接</a>}
      <div className="voice-feedback">
        <div aria-live="polite">
          {notice&&<span className="voice-notice">{notice}</span>}
          {current&&<span className="voice-current" data-running={!!head?.running}>{current}</span>}
          {pending&&<span className="voice-pending">{pending}</span>}
          {partial&&<span className="voice-caption">{partial}</span>}
          {left>=0&&<span>{left}s 后挂断</span>}
        </div>
        {hasSteps&&<button className="voice-steps" type="button" aria-label="指令步骤" aria-expanded={expanded}
          onMouseDown={e=>e.preventDefault()} onClick={toggle}>
          <svg viewBox="0 0 20 20" width="16" height="16" fill="none" stroke="currentColor" strokeWidth="1.7" strokeLinecap="round" aria-hidden="true">
            <path d="M5 8l5 5 5-5"/>
          </svg>
        </button>}
      </div>
      </div>}
    </VoiceIsland>}
  </>;
}
