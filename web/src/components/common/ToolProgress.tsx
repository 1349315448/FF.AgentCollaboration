import {useLayoutEffect,useRef,useState,type ReactNode} from "react";
import "./toolProgress.css";

type Step={id?:string;name:string;status:string;elapsedMs?:number|null;target?:string};
export function ToolProgress<T extends Step>({tools,detail,locate=0}:{
  tools:T[];detail?:(tool:T)=>ReactNode;locate?:number;
}) {
  const list=useRef<HTMLUListElement>(null);
  const [paused,setPaused]=useState<number|null>(null);
  const [selected,setSelected]=useState<number>();
  const lastLocate=useRef(0);
  const lastFailure=useRef(-1);

  const failures=tools.flatMap((tool,i)=>tool.status==="failed"?[i]:[]);
  function jump(index:number) {
    const box=list.current;
    if(!box) return;
    const row=box.children[index] as HTMLElement;
    if(!row) return;
    box.scrollTop=row.offsetTop-2*row.offsetHeight;
    setPaused(box.scrollHeight-box.clientHeight-box.scrollTop>1 ? tools.length : null);
    row.focus({preventScroll:true});
  }
  useLayoutEffect(()=>{
    const box=list.current;
    if(!box) return;
    if(locate!==lastLocate.current && failures.length){
      lastLocate.current=locate;
      const index=failures.find(i=>i>lastFailure.current)??failures[0];
      lastFailure.current=index;
      jump(index);
    } else if(paused===null) box.scrollTop=box.scrollHeight;
  },[tools.length,paused,locate,failures.length]);
  return <div className="tool-progress">
    <ul ref={list} aria-label="工具执行步骤" onScroll={e=>{
      const el=e.currentTarget;
      if(el.scrollHeight-el.clientHeight-el.scrollTop<=1) setPaused(null);
      else setPaused(n=>n??tools.length);
    }}>
      {tools.map((tool,i)=>{
        const label=tool.target?tool.name+" · "+tool.target:tool.name;
        const row=<><span>{tool.status==="failed"?"✗ 失败":tool.status==="completed"?"✓ 完成":"进行中"}</span>
          <span title={label}>{label}</span>
          <span>{tool.elapsedMs==null?"—":tool.elapsedMs<1000?tool.elapsedMs+"ms":(tool.elapsedMs/1000).toFixed(1)+"s"}</span></>;
        return <li key={tool.id??i} data-status={tool.status} tabIndex={-1}>
          {detail?<button type="button" aria-expanded={selected===i} onClick={()=>setSelected(selected===i?undefined:i)}>{row}</button>:<div>{row}</div>}
        </li>;
      })}
    </ul>
    {paused!==null && <button type="button" className="text-button tool-latest" onClick={()=>setPaused(null)}>
      ↓ {tools.length>paused?"新增 "+(tools.length-paused)+" 条":"回到最新"}</button>}
    {detail && selected!=null && tools[selected] && detail(tools[selected])}
  </div>;
}
