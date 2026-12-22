import {useEffect,useRef,useState} from "react";
import {selectedTopicId,useWorkbench,type WorkbenchAlert} from "../store/workbenchStore";
import {fullControlWorkbench} from "../services/workbenchPage";
import {toast} from "../services/feedback";
import "../styles/globalIsland.css";

const sticky=(a:WorkbenchAlert)=>a.kind==="approval" || a.kind==="interrupt";
const key="ff.seenInterrupts";
function seenInterrupts():string[]{
  try{return JSON.parse(sessionStorage.getItem(key)??"[]");}catch{return [];}
}

export function GlobalIsland({onJump}:{onJump:(item:WorkbenchAlert)=>Promise<void>}) {
  const items=useWorkbench().snapshot?.alerts;
  const known=useRef<Set<string>|null>(null);
  const [seen,setSeen]=useState(seenInterrupts);
  const [recent,setRecent]=useState<string[]>([]);
  const [open,setOpen]=useState(false);
  const [paused,pause]=useState(false);
  const [busy,setBusy]=useState(false);
  const [leaving,setLeaving]=useState(false);
  const [visible,setVisible]=useState(!document.hidden);
  useEffect(()=>{
    const update=()=>{setVisible(!document.hidden);pause(false);};
    document.addEventListener("visibilitychange",update);
    return ()=>document.removeEventListener("visibilitychange",update);
  },[]);
  useEffect(()=>{
    if(!items)return;
    const prev=known.current;
    known.current=new Set(items.map(a=>a.id));
    const fresh=items.filter(a=>prev && !prev.has(a.id));
    if(!fresh.length || document.hidden)return;
    const flash=fresh.filter(a=>!sticky(a)).map(a=>a.id);
    if(flash.length)setRecent(ids=>[...flash,...ids]);
    setOpen(true);
  },[items]);
  useEffect(()=>{
    setLeaving(false);
    if(!recent.length || paused || !visible)return;
    const shrink=setTimeout(()=>setLeaving(true),4200);
    const timer=setTimeout(()=>{setRecent([]);setOpen(false);},4500);
    return ()=>{clearTimeout(shrink);clearTimeout(timer);};
  },[recent,paused,visible]);
  if(!fullControlWorkbench || !items || !visible)return null;
  const rows=items.filter(a=>sticky(a)? !seen.includes(a.id) : recent.includes(a.id));
  if(!rows.length)return null;
  const approvals=rows.filter(a=>a.kind==="approval").length;
  const stops=rows.filter(a=>a.kind==="interrupt").length;
  const extra=rows.length-(approvals||stops||recent.length);
  async function jump(item:WorkbenchAlert){
    setBusy(true);
    try {
      await onJump(item);
      if(selectedTopicId!==item.topicId){toast("未能打开目标小组","error");return;}
      if(item.kind==="interrupt"){
        const next=[item.id,...seen].slice(0,100);
        setSeen(next);
        try{sessionStorage.setItem(key,JSON.stringify(next));}catch{/* 本页仍保留已读状态 */}
      }
      setRecent(ids=>ids.filter(id=>id!==item.id));
      setOpen(false);
      pause(false);
    }finally{setBusy(false);}
  }
  return <aside className="global-island" aria-label="工作台通知" data-open={open&&!leaving} data-exit={leaving&&!approvals&&!stops}
    onMouseEnter={()=>pause(true)} onMouseLeave={()=>pause(false)}
    onFocus={e=>{if(e.target.matches(":focus-visible"))pause(true);}} onBlur={e=>{if(!e.currentTarget.contains(e.relatedTarget))pause(false);}}
    onKeyDown={e=>{if(e.key==="Escape")setOpen(false);}}>
    <button className="island-heading" aria-expanded={open} onClick={()=>setOpen(!open)}>
      {approvals>0&&<span data-kind="approval">待审批 · {approvals}</span>}
      {(open||!approvals)&&stops>0&&<span data-kind="interrupt">异常停工 · {stops}</span>}
      {!open&&extra>0&&<span>另有 {extra} 条</span>}
      {(open||(!approvals&&!stops))&&recent.length>0&&<span data-kind="reply">新消息 · {recent.length}</span>}
      <span aria-hidden="true">{open?"⌃":"⌄"}</span>
    </button>
    <div className="island-body" inert={!open}><div>
      {rows.map(a=><button key={a.id} disabled={busy} onClick={()=>void jump(a)}>
        <span data-kind={a.kind}>{a.title}</span>
        <span><strong>{a.sender}</strong><small>{a.project.split(/[\\/]/).pop()} · {a.topicName}</small></span>
        <span>{a.kind==="approval"?"去处理":"查看"} ›</span>
      </button>)}
    </div></div>
  </aside>;
}
