import {useLayoutEffect,useRef,useSyncExternalStore} from "react";
import {createPortal} from "react-dom";
import {useIslandNotices,type IslandProps} from "../services/useIslandNotices";
import "../styles/globalIsland.css";
import {briefingNotice,subscribeBriefing} from "../services/voiceBriefing";
import {VoiceControl} from "./VoiceControl";

// Only float over the desktop bar when the actual controls leave the centre free.
function useIslandPosition(shown:boolean,expanded:boolean,dialog:HTMLDialogElement|null,chatVisible:boolean,firstId?:string){
  const ref=useRef<HTMLElement>(null);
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
        root.style.setProperty("--vv-top",Math.max(0,Math.round(viewport?.offsetTop??0))+"px");
        root.style.setProperty("--mobile-notice-height",(island?island.offsetHeight+6:0)+"px");
        island?.style.removeProperty("top");
        island?.style.removeProperty("left");
        island?.style.removeProperty("max-width");
        return;
      }
      root.style.removeProperty("--mobile-notice-height");
      const box=head.getBoundingClientRect();
      if(island && dialog && header && title && wide){
        const bar=header.getBoundingClientRect();
        const start=title.getBoundingClientRect().right,end=wide.getBoundingClientRect().left;
        const gap=end-start,center=(start+end)/2;
        if(!expanded && gap>=140){
          island.style.maxWidth=Math.min(440,gap-16)+"px";
          island.style.left=center+"px";
          island.style.top=bar.top+(bar.height-island.offsetHeight)/2+"px";
        }else{
          const left=Math.max(bar.left,categories?.getBoundingClientRect().right??bar.left)+8;
          const rightEdge=bar.right-8;
          island.style.maxWidth=Math.max(0,rightEdge-left)+"px";
          const half=island.offsetWidth/2;
          island.style.left=Math.min(rightEdge-half,Math.max(left+half,gap<140?rightEdge:center))+"px";
          island.style.top=bar.bottom+6+"px";
        }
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
      observer.disconnect();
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
  const briefing=useSyncExternalStore(subscribeBriefing,briefingNotice)===latest?.id;
  const voice=<VoiceControl settings={settings}/>;
  if(!shown)return <>{voice}</>;
  const single=open && rows.length===1?rows[0]:undefined;
  const mixed=new Set(rows.map(a=>a.kind)).size>1;
  const mute=open && hasSticky && <button className="island-dismiss" disabled={busy} onClick={dismiss}>暂不提醒</button>;
  const history=old>0 && <p className="island-history">另有 {old} 条 24h 前旧审批，请在原话题处理</p>;
  const arrow=<svg aria-hidden="true" width="11" height="11" viewBox="0 0 12 12"><path d="M2 4l4 4 4-4" stroke="currentColor" strokeWidth="1.5" fill="none"/></svg>;
  const island=<aside popover="manual" ref={ref} className="global-island" aria-label="工作台通知" data-single={!!single} data-open={open&&!leaving} data-flash={!!latest} data-exit={leaving&&!hasSticky}
    onMouseEnter={()=>pause(true)} onMouseLeave={()=>pause(false)}
    onFocus={e=>{if(e.target.matches(":focus-visible"))pause(true);}} onBlur={e=>{if(!e.currentTarget.contains(e.relatedTarget))pause(false);}}
    onKeyDown={e=>{if(e.key==="Escape")setOpen(false);}}>
    <div className="island-top">
      {single ? <>
        <div className="island-body"><div>
          <button disabled={busy} onClick={()=>void activate(single)}>
            <span data-kind={single.kind} aria-hidden="true"/>
            <span>{[single.title,single.subtitle,single.sender && "@"+single.sender.replace(/^@/,"")].filter(Boolean).join(" · ")}</span>
            <span>{single.actionLabel??"查看"}</span>
          </button>
        </div></div>
        {mute}
        <button className="island-heading" aria-label="收起通知" aria-expanded={true} onClick={()=>{pause(false);setOpen(false);}}>{arrow}</button>
      </> : latest ? <>
        <button className="island-latest" disabled={busy} onClick={()=>void activate(latest)}>
          <span data-kind={latest.kind} aria-hidden="true"/>
          <span aria-live="polite">{briefing?"汇报中 · "+latest.title:<> {latest.subtitle && latest.subtitle+" · "}{latest.sender && "@"+latest.sender.replace(/^@/,"")+" "}{latest.title}</>}</span>
          {briefing&&<strong className="brief-jump">切去看看</strong>}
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
        {mute}
      </>}
    </div>
    {single ? history : <div className="island-body" inert={!open}><div>
      {rows.map(a=><button key={a.id} disabled={busy} onClick={()=>void activate(a)}>
        {mixed && <span data-kind={a.kind}>{a.title}</span>}
        <span className="island-source"><strong>{a.sender}</strong><small>{a.subtitle}</small></span>
        <span>{a.actionLabel??"查看"} ›</span>
      </button>)}
      {history}
    </div></div>}
  </aside>;
  return <>{voice}{dialog?createPortal(island,dialog):island}</>;
}
