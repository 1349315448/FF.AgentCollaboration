import { findMessage } from "./ChatWindow";
import { useEffect, useMemo, useState } from "react";
import { request } from "../../services/api";
import { openChatRecipient } from "../../services/navigation";
import { engineLogoSvg } from "../../services/engineLogos";
import { useEngineQuota, isLowQuota } from "../../services/engineQuota";
import { modelLabel, modelTitle, useWorkbench, type Snapshot, type Topic, type WindowView } from "../../store/workbenchStore";
import { WorkspaceIcon } from "../layout/WorkspaceIcon";
import { supervisionByActivity, supervisionStatus } from "../workspace/agentSupervision";
import { isOpenQuestion, type ChatPost, type ChatPresence, type ChatTarget } from "./chatModel";
import { chatOverview, type OverviewEntry } from "./chatOverview";

function memberInitial(name:string) {
  const clean=name.replace(/^@/,"").trim();
  return clean ? Array.from(clean)[0] : "A";
}

function MemberRow({person,view,snapshot,topic,canSend,close,notice}:{
  person:ChatTarget; view?:WindowView; snapshot?:Snapshot; topic:Topic;
  canSend:boolean; close:()=>void; notice:(message:string)=>void;
}) {
  const {supervision,status}=view ? supervisionStatus(view,snapshot) :
    {supervision:supervisionByActivity[person.activity??"offline"],status:person.status};
  const leader=person.key===topic.leaderWindowId;
  const logo=engineLogoSvg(view?.agent.engine);
  const model=view ? modelLabel(view.agent) : undefined;
  const modelTip=view ? modelTitle(view.agent) : undefined;
  const quota=useEngineQuota(view?.agent.engine ?? "",view?.agent.project,view?.agent.sessionModel ?? view?.agent.model);
  const quotaValue=quota?.value;
  const metaTitle=[modelTip,quota?.title].filter(Boolean).join(" · ");
  return <button key={person.key} className="chat-activity-member" disabled={!canSend || person.referenceOnly}
    title={[person.name,modelTip,quota?.value].filter(Boolean).join(" · ")}
    onClick={()=>{
      close();
      void openChatRecipient(topic.id,[person.key],()=>notice("该 Agent 当前不可联系"));
    }}>
    <span className="chat-activity-avatar" data-status={supervision} data-leader={leader||undefined} data-logo={logo?"true":undefined} aria-hidden="true">
      {logo ? <span className="chat-activity-logo" dangerouslySetInnerHTML={{__html:logo}}/> : memberInitial(person.name)}
      <i className="chat-activity-dot"/>
    </span>
    <span className="chat-activity-main">
      <span className="chat-activity-name">{person.name}</span>
      {(model || quotaValue) && <small className="chat-activity-meta" title={metaTitle || undefined}>
        {model && <span className="chat-activity-model">{model}</span>}
        {quotaValue && <span className="chat-activity-quota" data-low={isLowQuota(quotaValue)||undefined}>{quotaValue}</span>}
      </small>}
    </span>
    <small className="chat-activity-state" data-status={supervision}>{status}</small>
  </button>;
}

export function ChatActivity({topic,posts,targets,presence,collapsed,drawer,close,canSend,notice}:{
  topic:Topic; posts:ChatPost[]; targets:ChatTarget[]; presence:Map<string,ChatPresence>; collapsed:boolean; drawer:boolean;
  close:()=>void; canSend:boolean; notice:(message:string)=>void;
}) {
  const {rosters,snapshot}=useWorkbench();
  const members=rosters.get(topic.id)?.members??[];
  const people=targets.filter(t=>t.kind==="agent" && t.groupId===topic.id+"/members")
    .sort((a,b)=>Number(b.key===topic.leaderWindowId)-Number(a.key===topic.leaderWindowId));
  const online=people.filter(person=>{
    const member=members.find(w=>w.agent.id===person.key);
    return member ? member.agent.online : person.activity && !["offline","finished"].includes(person.activity);
  }).length;
  const {pending,liveTasks,files}=useMemo(()=>chatOverview(posts,presence),[posts,presence]);

  useEffect(()=>{
    if(!drawer)return;
    const escape=(event:KeyboardEvent)=>{if(event.key==="Escape")close();};
    window.addEventListener("keydown",escape);
    return ()=>window.removeEventListener("keydown",escape);
  },[drawer,close]);

  const [closing,setClosing]=useState<string>();
  async function closeQuestion(id:string) {
    setClosing(id);
    try {
      await request("/topics/"+topic.id+"/confirmations/"+id+"/decide",{method:"POST",body:{decision:"close"}});
    } catch(error) { notice((error as Error).message); }
    finally { setClosing(undefined); }
  }

  function section(title:string,entries:OverviewEntry[],isFiles=false){
    if(!entries.length)return null;
    return <section><h3>{title} <small>{entries.length}</small></h3>
      {entries.map(({post,label,meta},index)=><div key={post.id+":"+index} className="chat-overview-row">
      <button type="button" title={label+" · "+meta} onClick={()=>{
        close();
        findMessage(document.querySelector("#group-chat .chat-thread"),post.id,el=>el.scrollIntoView({block:"center"}));
      }}>
        {isFiles && <span className="chat-activity-file-icon" aria-hidden="true"><WorkspaceIcon name="docs"/></span>}
        <span>{label}</span><small>{meta}</small>
      </button>
      {entries===pending && canSend && isOpenQuestion(post.confirmation) && <button type="button"
        className="chat-close-question" aria-label={"关闭问题："+label} title="关闭问题并通知提问人，不选择任何选项"
        disabled={!!closing} onClick={()=>void closeQuestion(post.id)}>{closing===post.id?"…":"×"}</button>}
      </div>)}
    </section>;
  }

  return <>
    {drawer && <button className="activity-shade" aria-label="收起群概览" onClick={close}/>}
    <aside className="chat-activity" aria-label="群概览" data-collapsed={collapsed} data-drawer={drawer}>
      <header>群概览<button className="activity-small" onClick={close} aria-label="关闭群概览">×</button></header>
      {people.length>0 && <details className="overview-members">
        <summary>成员 · {online}/{people.length} 在线</summary>
        {people.map(person=><MemberRow key={person.key} person={person}
          view={members.find(w=>w.agent.id===person.key)} snapshot={snapshot}
          topic={topic} canSend={canSend} close={close} notice={notice}/>)}
      </details>}
      {section("需要你处理",pending)}
      {section("正在处理",liveTasks)}
      {!pending.length && !liveTasks.length && <p className="overview-empty">暂无待办或进行中的任务</p>}
      {section("最近文件",files,true)}
    </aside>
  </>;
}
