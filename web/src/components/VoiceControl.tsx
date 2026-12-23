import {useEffect,useLayoutEffect,useRef,useState,type ReactNode} from "react";
import {createPortal} from "react-dom";
import {request} from "../services/api";
import {pageId,fullControlWorkbench} from "../services/workbenchPage";
import {callVoice,type Draft} from "../services/voiceSession";
import {autoEnabled,autoKey,routineMessage,uniqueRecipient} from "../services/voiceDelivery";
import "../styles/voiceControl.css";

import {bindAnswer,briefingEnabled,leaveStandby,setAddress} from "../services/voiceBriefing";

interface Options {enabled:boolean;addressAs?:string}
function api<T>(route:string,body?:unknown){
  return request<T>("/voice/"+route,{method:body?"POST":"GET",headers:{"X-FF-View":pageId},body});
}
// A modal makes everything outside it inert, even a popover in the top layer.
function VoiceIsland({children,kind}:{children:ReactNode;kind:string}){
  const [host,setHost]=useState<Element>(document.body);
  const ref=useRef<HTMLElement>(null);
  useLayoutEffect(()=>{
    function sync(){
      const modal=Array.from(document.querySelectorAll("dialog:modal")).at(-1);
      setHost(modal??document.body);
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
    const root=document.documentElement;
    const measure=()=>root.style.setProperty("--mobile-voice-height",(el.offsetHeight+6)+"px");
    const observer=new ResizeObserver(measure);
    observer.observe(el);
    measure();
    return ()=>{
      observer.disconnect();
      root.style.removeProperty("--mobile-voice-height");
      if(el.isConnected)el.hidePopover?.();
    };
  },[host]);
  return createPortal(<aside className="voice-island" data-state={kind} ref={ref}
    popover="manual" aria-live="polite" aria-label="语音助手">{children}</aside>,host);
}

function VoicePreview({children}:{children:ReactNode}){
  const ref=useRef<HTMLDivElement>(null);
  const [overflow,setOverflow]=useState(false),[expanded,setExpanded]=useState(false);
  useLayoutEffect(()=>{
    const el=ref.current;
    if(!el)return;
    function measure(){
      if(!el)return;
      // Measure two lines without the arrow so it cannot cause its own overflow.
      const scroll=el.scrollTop;
      el.dataset.measuring="true";
      const clipped=el.scrollHeight>el.clientHeight+1;
      delete el.dataset.measuring;
      el.scrollTop=el.dataset.expanded==="true"?scroll:0;
      setOverflow(clipped);
      if(!clipped)setExpanded(false);
    }
    const observer=new ResizeObserver(measure);
    observer.observe(el);
    measure();
    return ()=>observer.disconnect();
  },[]);
  return <>
    <div ref={ref} className="voice-preview" data-expanded={expanded}>{children}</div>
    {overflow&&<button type="button" className="voice-expand" aria-expanded={expanded}
      aria-label={expanded?"收起全文":"展开全文"} onClick={()=>setExpanded(value=>!value)}>
      <svg aria-hidden="true" viewBox="0 0 12 12" fill="none" stroke="currentColor" strokeWidth="1.5">
        <path d="M2 4l4 4 4-4"/>
      </svg>
    </button>}
  </>;
}

function Wave(){
  return <span className="voice-wave" aria-hidden="true"><i/><i/><i/><i/><i/></span>;
}

export function VoiceControl({settings}:{settings:boolean}){
  const [enabled,enable]=useState(false),[muted,mute]=useState(false);
  const [link,offer]=useState("");
  const answering=useRef(false);
  const [draft,show]=useState<Draft>(),[notice,note]=useState(""),[status,label]=useState("");
  const [left,count]=useState(-1),[busy,wait]=useState(false);
  const [slot,setSlot]=useState<HTMLElement|null>(null);
  const call=useRef<ReturnType<typeof callVoice>|null>(null);
  const meter=useRef<HTMLSpanElement>(null);
  function level(value:number){
    const el=meter.current;
    if(!el)return;
    el.dataset.sound=String(value>0);
    el.style.setProperty("--volume",String(value));
  }
  const pending=useRef<Draft|undefined>(undefined);
  const deciding=useRef(false);
  const [seconds,tick]=useState<number|null>(null);
  function discard(){
    const item=pending.current;
    stop();done("");
    if(item&&!deciding.current)void api("cancel",item.card).catch(()=>{
      // Never retry a discarded card. Revocation may have invalidated it already.
      if(!document.hidden)console.warn("语音卡已在本页撤回，未收到服务端取消回执");
    });
  }
  function stop(){call.current?.cancel();}
  function done(text:string,next?:Draft){
    tick(null);call.current=null;pending.current=next;show(next);label("");note(text);
    answering.current=false;
    if(text==="额度已尽"||text==="无权限"){enable(false);leaveStandby();}
    if(text==="已断开"||text==="无法使用麦克风，请检查浏览器权限")leaveStandby();
  }
  function begin(briefing?:string){
    if(call.current||!enabled||pending.current||document.hidden||settings)return;
    if(briefing&&document.querySelector("dialog:modal"))return;
    answering.current=!!briefing;
    count(-1);mute(false);note("");offer("");label("连接中");
    try{call.current=callVoice("continuous",{end:done,status:label,level,silence:count,link:offer},briefing);}
    catch{done("此浏览器不支持语音通话");}
  }
  const latest=useRef(begin);
  useLayoutEffect(()=>{latest.current=begin;});
  useEffect(()=>bindAnswer(topic=>latest.current(topic)),[]);
  useEffect(()=>{
    if(!link)return;
    const clear=setTimeout(()=>offer(""),15000);
    return ()=>clearTimeout(clear);
  },[link]);
  async function decide(action:"cancel"|"confirm"){
    if(!draft||deciding.current||pending.current!==draft)return;
    deciding.current=true;wait(true);
    try{
      await api(action==="confirm"?"confirm":"cancel",draft.card);
      if(pending.current!==draft)return;
      done(action==="confirm"?"已发送":"已撤回");
    }catch(e){
      if(pending.current===draft)done((e as Error).message);
    }finally{deciding.current=false;wait(false);}
  }
  useEffect(()=>{
    if(!draft||draft.card.external||busy||!autoEnabled()||!routineMessage(draft.card.body))return;
    const item=draft;
    const controller=new AbortController();
    const {signal}=controller;
    let timer=0;
    const safe=()=>!signal.aborted&&pending.current===draft&&!deciding.current;
    const allowed=()=>!document.hidden&&autoEnabled()&&!document.querySelector("dialog:modal")&&
      document.getElementById("connection")?.dataset.state==="online"&&
      Date.parse(draft.card.expiresAt)>Date.now()+1500;
    async function countdown(){
      if(!safe())return;
      if(!allowed()||Date.parse(item.card.expiresAt)<Date.now()+5000){discard();return;}
      try{
        if(!await uniqueRecipient(item,signal)||!safe())return;
        if(!allowed()){discard();return;}
        tick(3);
        let remaining=3;
        timer=window.setInterval(()=>{
          if(!safe())return;
          if(!allowed()){discard();return;}
          if(--remaining>0){tick(remaining);return;}
          clearInterval(timer);
          void verify();
        },1000);
      }catch{if(safe())discard();}
    }
    async function verify(){
      try{
        const unique=await uniqueRecipient(item,signal);
        if(!safe())return;
        if(!unique||!allowed()){discard();return;}
        void decide("confirm");
      }catch{if(safe())discard();}
    }
    void countdown();
    return ()=>{controller.abort();clearInterval(timer);};
  },[draft,busy]);
  useEffect(()=>{
    if(!draft)return;
    const timer=setTimeout(()=>{
      if(!deciding.current&&pending.current===draft)done("确认已过期");
    },Date.parse(draft.card.expiresAt)-Date.now());
    return ()=>clearTimeout(timer);
  },[draft]);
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
    function endAnswer(){if(answering.current)stop();}
    function close(){leaveStandby();offer("");discard();}
    function preference(e:StorageEvent){if(!briefingEnabled())leaveStandby();if(pending.current&&(e.key===autoKey||e.key===null))close();}
    function changed(){if(pending.current)discard();refresh();}
    function visibility(){if(document.hidden)close();else refresh();}
    function refresh(){
      if(locked)return;
      const version=++seq;
      if(!pageId||document.getElementById("connection")?.dataset.state!=="online"){
        close();enable(false);return;
      }
      void api<Options>("availability").then(data=>{
        if(version!==seq)return;
        setAddress(data.addressAs??"");
        if(!data.enabled)close();
        enable(data.enabled);
      }).catch(()=>{if(version===seq){enable(false);close();}});
    }
    const el=document.getElementById("connection");
    let online=el?.dataset.state==="online";
    const observer=new MutationObserver(()=>{
      const next=el?.dataset.state==="online";
      if(next!==online){online=next;refresh();}
    });
    let locked=false;
    function lock(){locked=true;seq++;enable(false);close();}
    function unlock(){if(locked){locked=false;refresh();}}
    window.addEventListener("ff:page-retired",lock);
    // main.tsx unmounts the workbench synchronously in its bubble listener.
    window.addEventListener("ff:privacy-locked",lock,true);
    window.addEventListener("ff:privacy-unlocked",unlock);
    if(el)observer.observe(el,{attributes:true,attributeFilter:["data-state"]});
    refresh();
    window.addEventListener("ff:standby-off",endAnswer);
    window.addEventListener("ff:voice-settings",changed);
    window.addEventListener("ff:voice-preference",close);
    window.addEventListener("storage",preference);
    document.addEventListener("visibilitychange",visibility);
    window.addEventListener("pagehide",close,true);
    window.addEventListener("offline",close);
    return ()=>{
      seq++;discard();observer.disconnect();
      window.removeEventListener("ff:page-retired",lock);
      window.removeEventListener("ff:privacy-locked",lock,true);
      window.removeEventListener("ff:privacy-unlocked",unlock);
      window.removeEventListener("ff:standby-off",endAnswer);
      window.removeEventListener("ff:voice-settings",changed);
      window.removeEventListener("ff:voice-preference",close);
      window.removeEventListener("storage",preference);
      document.removeEventListener("visibilitychange",visibility);
      window.removeEventListener("pagehide",close,true);
      window.removeEventListener("offline",close);
    };
  },[]);
  useEffect(()=>{if(settings&&pending.current)discard();},[settings]);
  useEffect(()=>{
    function key(e:KeyboardEvent){
      if(e.key==="Escape"&&(call.current||draft)){
        e.preventDefault();e.stopPropagation();
        if(draft)void decide("cancel");else stop();
        return;
      }
      if(e.repeat||e.defaultPrevented||!enabled||settings||draft||e.code!=="Space"||e.ctrlKey||e.metaKey||
        document.querySelector("dialog[open]"))return;
      if(!e.altKey&&(e.target as Element)?.closest?.("input,textarea,select,button,[contenteditable],.xterm"))return;
      e.preventDefault();
      if(call.current)stop();else begin();
    }
    window.addEventListener("keydown",key,true);
    return ()=>window.removeEventListener("keydown",key,true);
  });
  const playing=status==="正在播放";
  const manual=!!link&&!draft;
  const state=draft?"confirm":notice||manual&&!status?"notice":muted?"muted":playing?"playing":"listening";
  const caption=muted?"已静音":playing?"播报中":status;
  return <>
    {enabled&&slot&&createPortal(<button type="button" className="voice-toggle" aria-label="语音助手"
      title="语音助手 (Alt+Space)" disabled={!!draft||!!status||busy} onClick={()=>begin()}><Wave/></button>,slot)}
    {(draft||notice||status||manual)&&<VoiceIsland kind={state}>
      {manual&&<a className="voice-link" href={link} target="_blank" rel="noopener noreferrer" onClick={()=>offer("")}>打开链接</a>}
      {draft&&seconds!==null?<div className="voice-countdown">
        <VoicePreview key={draft.card.confirmCardId}>即将发送 → @{draft.recipient}：{draft.card.body}</VoicePreview>
        <strong>{seconds}s</strong>
        <button disabled={busy} onClick={()=>void decide("cancel")}>撤回</button>
      </div>:draft?<div className="voice-confirm" aria-label="待确认">
        <VoicePreview key={draft.card.confirmCardId}><strong>{draft.topic} · {draft.card.external&&`外协 ${draft.node??""} · `}@{draft.recipient}：</strong>{draft.card.body}</VoicePreview>
        <div className="voice-actions">
          <button disabled={busy} onClick={()=>void decide("cancel")}>取消</button>
          <button disabled={busy} className="voice-send" onClick={()=>void decide("confirm")}>发送</button>
        </div>
      </div>:manual&&!status?null:notice?<span className="voice-notice" title={notice}>{notice}</span>:<>
        <button type="button" className="voice-body" aria-label={muted?"取消静音":"静音"} aria-pressed={muted}
          title={muted?"取消静音":"静音"} onClick={()=>{call.current?.setMuted(!muted);mute(!muted);}}>
          <span ref={meter} className="voice-wave voice-meter" aria-hidden="true"><i/><i/><i/><i/><i/></span>
          <span className="voice-state">{caption}{left>=0&&" · "+left+"s 后挂断"}</span>
        </button>
        <button type="button" aria-label="挂断" title="挂断" className="voice-end" onClick={stop}>
          <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" aria-hidden="true">
            <path d="M7 7l10 10M17 7 7 17"/>
          </svg>
        </button>
      </>}
    </VoiceIsland>}
  </>;
}
