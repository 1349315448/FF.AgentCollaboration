import {useLayoutEffect,useRef} from "react";
import {createPortal} from "react-dom";
import {useIslandNotices,type IslandProps} from "../services/useIslandNotices";
import type {GlobalNotice} from "../store/notifications";
import "../styles/globalIsland.css";
import {VoiceControl} from "./VoiceControl";

// Only float over the desktop bar when the actual controls leave the centre free.
function useIslandPosition(shown:boolean,expanded:boolean,dialog:HTMLDialogElement|null,chatVisible:boolean,firstId?:string){
  const ref=useRef<HTMLElement>(null);
  const pillHeight=useRef(28);
  // Reinsert above the modal on a new notice, never on a timer tick or arrow click.
  const modalNotice=dialog ? firstId : undefined;
  useLayoutEffect(()=>{
    const island=ref.current;
    if(!island)return;
    island.showPopover?.();
    return ()=>island.hidePopover?.();
  },[shown,dialog,modalNotice]);
  useLayoutEffect(()=>{
    const head=document.querySelector<HTMLElement>(".workbench-head");
    if(!head)return;
    const island=ref.current;
    const chat=chatVisible?document.querySelector(".chat-header"):null;
    const nav=head.querySelector(".topbar-nav"),right=head.querySelector(".topbar-right");
    const header=dialog?.querySelector(".dialog-header"),title=dialog?.querySelector("#settings-title");
    const wide=dialog?.querySelector("#settings-wide"),categories=dialog?.querySelector(".settings-nav");
    const viewport=window.visualViewport;
    const root=document.documentElement;
    const position=()=>{
      if(innerWidth<768){
        dialog?.style.removeProperty("--notice-clearance");
        root.style.setProperty("--vv-top",Math.max(0,Math.round(viewport?.offsetTop??0))+"px");
        // Keep mobile flash bar below the topbar using the bar's own box to avoid ResizeObserver loops.
        const bar=head.querySelector(".topbar")??head;
        const barHeight=bar.getBoundingClientRect().height;
        const barInset=Math.max(0,bar.getBoundingClientRect().top-(viewport?.offsetTop??0));
        root.style.setProperty("--mobile-bar-height",Math.round(barHeight)+"px");
        root.style.setProperty("--mobile-bar-y",Math.round(barInset+barHeight+6)+"px");
        if(island && !expanded)pillHeight.current=island.offsetHeight;
        root.style.setProperty("--mobile-notice-height",(island?pillHeight.current+6:0)+"px");
        island?.style.setProperty("--panel-y",bar.getBoundingClientRect().bottom+6+"px");
        island?.style.removeProperty("top");
        island?.style.removeProperty("left");
        island?.style.removeProperty("max-width");
        return;
      }
      root.style.removeProperty("--mobile-notice-height");
      root.style.removeProperty("--mobile-bar-height");
      root.style.removeProperty("--mobile-bar-y");
      const box=head.getBoundingClientRect();
      if(island && dialog && header && title && wide){
        // The popover stays in the modal's top layer but uses viewport coordinates.
        island.style.left="50vw";
        island.style.top="6px";
        // Reserve the intersecting strip above the whole drawer, including its scrolling nav.
        const overlaps=island.getBoundingClientRect().right+6>dialog.getBoundingClientRect().left;
        dialog.style.setProperty("--notice-clearance",overlaps?(island.offsetHeight+12)+"px":"0px");
      }else if(island && nav && right){
        const space=(box.width-island.offsetWidth)/2-6;
        const below=expanded ||
          nav.getBoundingClientRect().right>box.left+space || right.getBoundingClientRect().left<box.right-space;
        const headerBottom=box.bottom;
        island.style.top=(below?headerBottom+6:box.top+6)+"px";
      }
      const bottom=island?island.offsetTop+island.offsetHeight:0;
      document.documentElement.style.setProperty("--notice-top",Math.max(box.bottom,bottom)+6+"px");
    };
    const observer=new ResizeObserver(position);
    for(const node of [head,nav,right,island,chat,header,title,wide,categories])if(node)observer.observe(node);
    dialog?.addEventListener("animationend",position);
    viewport?.addEventListener("resize",position);
    viewport?.addEventListener("scroll",position);
    position();
    return ()=>{
      viewport?.removeEventListener("resize",position);
      viewport?.removeEventListener("scroll",position);
      root.style.removeProperty("--vv-top");
      root.style.removeProperty("--mobile-notice-height");
      root.style.removeProperty("--mobile-bar-height");
      root.style.removeProperty("--mobile-bar-y");
      observer.disconnect();
      dialog?.style.removeProperty("--notice-clearance");
      dialog?.removeEventListener("animationend",position);
      island?.style.removeProperty("left");
      island?.style.removeProperty("max-width");
      document.documentElement.style.removeProperty("--notice-top");
    };
  },[shown,expanded,dialog,chatVisible]);
  return ref;
}

export function GlobalIsland(props:IslandProps){
  const {rows,old,approvals,stops,messages,latest,open,setOpen,pause,busy,leaving,
    shown,hasSticky,dismiss,activate,settings}=useIslandNotices(props);
  // A popover outside the active modal is still inert, even above its backdrop.
  const dialog=settings?document.querySelector<HTMLDialogElement>("#settings-dialog[open]"):null;
  const ref=useIslandPosition(shown,open&&!leaving,dialog,props.chatVisible,rows[0]?.id);
  useLayoutEffect(()=>{
    if(!open || !shown)return;
    // Consume the outside gesture before the underlying navigation or approval can act.
    const outside=(event:Event)=>{
      const node=ref.current;
      if(!node || event.composedPath().includes(node))return;
      event.preventDefault();
      event.stopImmediatePropagation();
      if(event.type==="click"){pause(false);setOpen(false);}
    };
    const events=["pointerdown","pointerup","click"];
    for(const type of events)window.addEventListener(type,outside,true);
    return ()=>{for(const type of events)window.removeEventListener(type,outside,true);};
  },[open,shown,ref,pause,setOpen]);
  const voice=<VoiceControl settings={settings}/>;
  if(!shown)return <>{voice}</>;
  const mixed=new Set(rows.map(a=>a.kind)).size>1;
  const row=(item:GlobalNotice)=><button key={item.id} disabled={busy} onClick={()=>void activate(item)}>
    <span data-kind={item.kind} aria-hidden="true"/>
    <span className="island-source">
      <strong title={item.sender}>{item.sender||item.title}</strong>
      {(item.listSubtitle||item.subtitle) && <small title={item.listSubtitle??item.subtitle}>{item.listSubtitle??item.subtitle}</small>}
    </span>
    {mixed && item.sender && <span className="island-kind">{item.title}</span>}
    <span className="island-action">{item.actionLabel??"查看"} ›</span>
  </button>;
  const arrow=<svg aria-hidden="true" width="11" height="11" viewBox="0 0 12 12"><path d="M2 4l4 4 4-4" stroke="currentColor" strokeWidth="1.5" fill="none"/></svg>;
  const island=<aside popover="manual" ref={ref} className="global-island" aria-label="工作台通知" data-open={open&&!leaving} data-flash={!!latest} data-exit={leaving&&!hasSticky}
    onMouseEnter={()=>pause(true)} onMouseLeave={()=>pause(false)}
    onFocus={e=>{if(e.target.matches(":focus-visible"))pause(true);}} onBlur={e=>{if(!e.currentTarget.contains(e.relatedTarget))pause(false);}}
    onKeyDown={e=>{if(open && e.key==="Escape"){e.preventDefault();e.stopPropagation();pause(false);setOpen(false);}}}>
    <div className="island-top">
      {latest ? <>
        <button className="island-latest" disabled={busy} onClick={()=>void activate(latest)}>
          <span data-kind={latest.kind} aria-hidden="true"/>
          <span aria-live="polite">{latest.title}{latest.sender && " · @"+latest.sender.replace(/^@/,"")}{latest.subtitle && " · "+latest.subtitle}</span>
        </button>
        <button className="island-expand" aria-label="展开通知列表" aria-expanded={false} onClick={()=>setOpen(v=>!v)}>
          {rows.length>1 && <small>+{rows.length-1}</small>}{arrow}
        </button>
      </> : <>
        <button className="island-heading" aria-expanded={open} onClick={()=>setOpen(!open)}>
          {approvals>0 && <span data-kind="approval">待审批 · {approvals}</span>}
          {(open||!approvals)&&stops>0 && <span data-kind="interrupt">异常停工 · {stops}</span>}
          {!open&&approvals>0&&stops>0 && <span>+{stops}</span>}
          {messages>0 && <span data-kind="reply">新消息 · {messages}</span>}
          {arrow}
        </button>
        {open && hasSticky && <button className="island-dismiss" disabled={busy} onClick={dismiss}>暂不提醒</button>}
      </>}
    </div>
    {open && <div className="island-body">
      <div>{rows.map(row)}</div>
      {old.length>0 && <details className="island-history">
        <summary>历史审批（{old.length}）</summary>
        {old.map(row)}
      </details>}
    </div>}
  </aside>;
  return <>{voice}{dialog?createPortal(island,dialog):island}</>;
}
