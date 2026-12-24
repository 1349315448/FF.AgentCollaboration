import {useLayoutEffect,useRef,useState} from "react";
import {request} from "../../services/api";
import {confirmationStatus,type UserConfirmation} from "./chatModel";
import "./actionProgress.css";

const labels:Record<string,string>={
  package_local:"打包",git_commit_push:"提交并推送",sign_offline:"离线签署",sign_online:"在线签署",
  publish_github_release:"发布工作台",publish_signaling_release:"发布信令",list_windows:"查询成员",
  list_schedules:"查询定时任务",create_topic_cache:"创建小组缓存"
};

export function ActionProgress({card,route,notice,interactive}:{card:UserConfirmation;route:string;notice:(s:string)=>void;interactive:boolean}){
  const track=useRef<HTMLDivElement>(null);
  const [busy,setBusy]=useState(false),[stopping,setStopping]=useState(false);
  const {status,result,request:action}=card;
  const fields=action.fields??[],steps=fields.filter(f=>f.role==="step");
  const done=result?.stepStatuses?.filter(s=>s==="已完成").length??0;
  const stoppingNow=stopping||result?.resolution==="terminating";
  const release=action.pluginId==="ff-workbench-release";
  const field=(key:string)=>fields.find(f=>f.label===key)?.value;
  const project=(field("项目")??card.project??"").split(/[\\/]/).filter(Boolean).at(-1);
  const targets=[...new Set(steps.map(s=>s.focus).filter(Boolean))];
  const scope=[project,field("窗口"),...targets].filter(Boolean).join(" · ");
  const active=result?.stepStatuses?.indexOf("进行中")??-1;
  useLayoutEffect(()=>{
    const box=track.current;
    if(!box||active<0)return;
    const current=box.children[active] as HTMLElement;
    if(!current)return;
    const right=current.offsetLeft+current.offsetWidth;
    if(right>box.scrollLeft+box.clientWidth)box.scrollLeft=right-box.clientWidth;
    if(current.offsetLeft<box.scrollLeft)box.scrollLeft=current.offsetLeft;
  },[active]);
  async function terminate(){
    if(busy||stoppingNow)return;
    setBusy(true);
    try{
      await request(route+"/flow",{method:"POST",body:{action:"terminate"}});
      setStopping(true);
    }catch(e){notice((e as Error).message);}
    finally{setBusy(false);}
  }
  return <div className="flow-progress">
    <div className="chat-confirmation-heading">
      <strong>{action.title}</strong>
      <span role="status" data-status={status}>{stoppingNow&&status==="running"?"终止中":confirmationStatus(card)}</span>
      {interactive&&card.canDecide&&status==="running"&&!stoppingNow&&
        <button type="button" className="text-button flow-stop" disabled={busy} onClick={()=>void terminate()}>终止</button>}
    </div>
    <div className="flow-focus" title={scope}>{scope}</div>
    <div ref={track} className="flow-track" role="list" aria-label="执行步骤" tabIndex={0}>
      {steps.map((f,i)=>{
        const state=result?.stepStatuses?.[i]??"未执行";
        const name=f.stepTool??f.value;
        return <div key={i} role="listitem" data-phase={state} title={f.value}>
          <strong>{i+1}. {(release||f.value.startsWith("@platform / "))?labels[name]??name:name}</strong>
          <span>{status==="pending"?f.label.slice(f.label.indexOf("·")+1).trim():state}</span>
        </div>;
      })}
    </div>
    <progress max={steps.length} value={done} aria-label="已完成步骤"/>
    <details><summary aria-label="授权范围与技术详情">详情</summary>
      {steps.map((f,i)=><p key={i}>{f.label} · {f.value}</p>)}
      <p>{action.summary}</p>
      {fields.filter(f=>f.role!=="step").map((f,i)=><p key={i}>{f.label} · {f.value}</p>)}
    </details>
  </div>;
}
