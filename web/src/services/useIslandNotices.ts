import {useEffect,useLayoutEffect,useRef,useState,useSyncExternalStore} from "react";
import {selectedTopicId,useWorkbench,type WorkbenchAlert} from "../store/workbenchStore";
import {currentNotices,finishFlash,inIsland,muteNotices,subscribeNotices,syncScopedNotices,type GlobalNotice} from "../store/notifications";
import {fullControlWorkbench} from "./workbenchPage";
import {settingsActive,subscribeSettingsActivity} from "../store/settingsActivity";
import {useCompactViewport,useMobileViewport} from "./mobileViewport";
import {cardInView,notifyChime,shouldAnnounce,unlockChimes} from "./notificationChime";
import {brief,briefingNotice,unlockBriefing} from "./voiceBriefing";
import {toast} from "./feedback";

const expires=(a:GlobalNotice)=>Date.parse(a.createdAt??"")+86_400_000;
const key="ff.seenInterrupts";
function seenInterrupts():string[]{
  try{return JSON.parse(sessionStorage.getItem(key)??"[]");}catch{return [];}
}

export interface IslandProps {
  chatVisible:boolean;
  onJump:(item:WorkbenchAlert)=>Promise<void>;
}

export function useIslandNotices({chatVisible,onJump}:IslandProps){
  const frame=useWorkbench();
  const mobile=useMobileViewport(),compact=useCompactViewport();
  const settings=useSyncExternalStore(subscribeSettingsActivity,settingsActive);
  const hidden=!mobile && (compact ? frame.workspaceSurface==="terminal" :
    frame.workspaceMode==="tiles" && frame.tilesChatHidden);
  const viewed=chatVisible && !hidden && !settings && !frame.switchingTopic ? frame.selectedTopicId : undefined;
  const alerts=frame.snapshot?.alerts;
  useEffect(()=>{
    window.addEventListener("pointerdown",unlockBriefing);
    window.addEventListener("keydown",unlockBriefing);
    window.addEventListener("pointerdown",unlockChimes);
    window.addEventListener("keydown",unlockChimes);
    return ()=>{
      window.removeEventListener("pointerdown",unlockBriefing);
      window.removeEventListener("keydown",unlockBriefing);
      window.removeEventListener("pointerdown",unlockChimes);
      window.removeEventListener("keydown",unlockChimes);
    };
  },[]);
  const [seen,setSeen]=useState(seenInterrupts);
  const jump=useRef(onJump);
  useLayoutEffect(()=>{jump.current=onJump;},[onJump]);
  useLayoutEffect(()=>{
    const records=(fullControlWorkbench?alerts??[]:[]).filter(a=>!seen.includes(a.id));
    syncScopedNotices("workbench",records.map(a=>({
      ...a,subtitle:a.project.split(/[\\/]/).pop()+" · "+a.topicName,
      sticky:a.kind==="approval" || a.kind==="interrupt",
      actionLabel:a.kind==="approval"?"去处理":"查看",
      onAction:async()=>{
        await jump.current(a);
        if(selectedTopicId!==a.topicId){toast("未能打开目标小组","error");return;}
        if(a.kind==="interrupt"){
          const next=[a.id,...seen].slice(0,100);
          setSeen(next);
          try{sessionStorage.setItem(key,JSON.stringify(next));}catch{/* 本页仍保留已读状态 */}
        }
      }
    })));
  },[alerts,seen]);
  const items=useSyncExternalStore(subscribeNotices,currentNotices);
  const known=useRef<Set<string>|null>(null);
  const [recent,setRecent]=useState<string[]>([]);
  const [open,setOpen]=useState(false);
  const [paused,pause]=useState(false);
  const [busy,setBusy]=useState(false);
  const [leaving,setLeaving]=useState(false);
  const [visible,setVisible]=useState(!document.hidden);
  const [now,setNow]=useState(Date.now);
  useEffect(()=>{
    const update=()=>{setNow(Date.now());setVisible(!document.hidden);pause(false);};
    document.addEventListener("visibilitychange",update);
    return ()=>document.removeEventListener("visibilitychange",update);
  },[]);
  useEffect(()=>{
    if(!visible)return;
    let next=Infinity;
    for(const a of items)if(a.kind==="approval" && expires(a)>=now)next=Math.min(next,expires(a));
    if(!Number.isFinite(next))return;
    const timer=setTimeout(()=>setNow(Date.now()),Math.min(Math.max(1,next-Date.now()+1),86_400_001));
    return ()=>clearTimeout(timer);
  },[items,visible,now]);

  // The chat page follows the snapshot on a separate debounce. Let its DOM catch up once.
  const current=useRef(viewed),covered=useRef(frame.inspectorOpen);
  const deferred=useRef(new Set<number>());
  useLayoutEffect(()=>{current.current=viewed;covered.current=frame.inspectorOpen;},[viewed,frame.inspectorOpen]);
  useEffect(()=>()=>{for(const timer of deferred.current)clearTimeout(timer);},[]);
  // Prime the first snapshot without replaying earlier replies. Track even the visible topic.
  useEffect(()=>{
    const prev=known.current;
    if(!prev && !alerts)return;
    if(items!==currentNotices())return;
    known.current=new Set(items.map(a=>a.id));
    if(!prev)return;
    const fresh=items.filter(a=>inIsland(a) && !prev.has(a.id) &&
      !(a.kind==="approval" && expires(a)<Date.now()));
    if(!fresh.length)return;
    function announce(){
      const live=currentNotices();
      const notices=fresh.filter(a=>live.some(n=>n.id===a.id) &&
        shouldAnnounce(a.kind,!!current.current && a.topicId===current.current,document.hidden,
          covered.current && !!a.sticky,a.sticky===true && a.topicId===current.current && cardInView(a.messageId)));
      if(!notices.length)return;
      if(!brief(notices))notifyChime(notices.map(a=>a.kind));
      else notices.sort((a,b)=>Number(b.id===briefingNotice())-Number(a.id===briefingNotice()));
      setRecent(ids=>[...new Set([...notices.map(a=>a.id),...ids])]);
    }
    if(!document.hidden && viewed && fresh.some(a=>a.sticky && a.topicId===viewed)){
      const timer=window.setTimeout(()=>{deferred.current.delete(timer);announce();},260);
      deferred.current.add(timer);
    }else announce();
  },[items,alerts,viewed]);

  const eligible=items.filter(a=>inIsland(a) && (!viewed || a.topicId!==viewed || (a.sticky && recent.includes(a.id))));
  const past=(a:GlobalNotice)=>a.kind==="approval" && expires(a)<now;
  const old=eligible.filter(past).length;
  const rows=eligible.filter(a=>!past(a) && (a.sticky || recent.includes(a.id)));
  const flash=rows.find(a=>a.id===recent[0])??rows.find(a=>recent.includes(a.id));
  const duration=flash?.durationMs??4500;
  const stickies=rows.filter(a=>a.sticky);
  const approvals=rows.filter(a=>a.kind==="approval").length;
  const stops=rows.filter(a=>a.kind==="interrupt").length;
  const messages=rows.length-approvals-stops;
  const latest=!open && (!leaving || !stickies.length)?flash:undefined;
  useEffect(()=>{
    setLeaving(false);
    if(!recent.length || paused || !visible)return;
    const shrink=setTimeout(()=>setLeaving(true),Math.max(0,duration-220));
    const timer=setTimeout(()=>{finishFlash(recent);setRecent([]);setOpen(false);},duration);
    return ()=>{clearTimeout(shrink);clearTimeout(timer);};
  },[recent,paused,visible,duration]);
  useEffect(()=>{
    if(!rows.length){setOpen(false);pause(false);}
  },[rows.length]);
  function dismiss(){
    muteNotices(stickies.map(a=>a.id));
    finishFlash(recent);
    setRecent([]);setOpen(false);pause(false);
  }
  async function activate(item:GlobalNotice){
    setBusy(true);
    try{
      await item.onAction?.();
      finishFlash(recent);
      setRecent([]);setOpen(false);pause(false);
    }finally{setBusy(false);}
  }
  return {settings,rows,old,approvals,stops,messages,latest,open,setOpen,pause,busy,leaving,
    shown:visible && rows.length>0,hasSticky:stickies.length>0,dismiss,activate};
}
