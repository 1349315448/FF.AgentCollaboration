import { useEffect } from "react";
import { openChatRecipient } from "../../services/navigation";
import { useWorkbench, type Topic } from "../../store/workbenchStore";
import { WorkstationCubicle } from "../workspace/WorkstationCubicle";
import { supervisionByActivity, supervisionStatus } from "../workspace/agentSupervision";
import type { ChatPost, ChatTarget } from "./chatModel";

type Entry = { post:ChatPost; label:string };

export function ChatActivity({topic,posts,targets,collapsed,drawer,close,canSend,notice}:{
  topic:Topic; posts:ChatPost[]; targets:ChatTarget[]; collapsed:boolean; drawer:boolean;
  close:()=>void; canSend:boolean; notice:(message:string)=>void;
}) {
  const {rosters,snapshot}=useWorkbench();
  const members=rosters.get(topic.id)?.members??[];
  const people=targets.filter(t=>t.kind==="agent" && t.groupId===topic.id+"/members")
    .sort((a,b)=>Number(b.key===topic.leaderWindowId)-Number(a.key===topic.leaderWindowId));
  const pending:Entry[]=[], tasks:Entry[]=[], files:Entry[]=[];
  for(const post of [...posts].reverse()){
    if(post.confirmation?.status==="pending") pending.push({post,label:post.confirmation.request.title});
    for(const auth of post.authorizations??[])
      if(auth.status==="pending") pending.push({post,label:auth.name});
    if(post.receipts.some(r=>!r.acknowledged && (r.work==="working" || r.work==="replying")))
      tasks.push({post,label:post.text || post.sender});
    for(const file of post.attachments)
      if(files.length<5) files.push({post,label:file.name});
  }
  useEffect(()=>{
    if(!drawer)return;
    const escape=(event:KeyboardEvent)=>{if(event.key==="Escape")close();};
    window.addEventListener("keydown",escape);
    return ()=>window.removeEventListener("keydown",escape);
  },[drawer,close]);

  function section(title:string,entries:Entry[]){
    if(!entries.length)return null;
    return <section><h3>{title} <small>{entries.length}</small></h3>
      {entries.map(({post,label},index)=><button key={post.id+":"+index} title={label} onClick={()=>{
        close();
        document.querySelector('#group-chat [data-message="'+CSS.escape(post.id)+'"]')?.scrollIntoView({block:"center"});
      }}><span>{label}</span><small>{post.sender}</small></button>)}
    </section>;
  }

  return <>
    {drawer && <button className="activity-shade" aria-label="收起群动态" onClick={close}/>}
    <aside className="chat-activity" aria-label="群动态" data-collapsed={collapsed} data-drawer={drawer}>
      <header>群动态<button className="activity-small" onClick={close} aria-label="关闭群动态">×</button></header>
      {people.length>0 && <section><h3>工位 <small>{people.length}</small></h3>
        {people.map(person=>{
          const view=members.find(w=>w.agent.id===person.key);
          const {supervision,status}=view ? supervisionStatus(view,snapshot) :
            {supervision:supervisionByActivity[person.activity??"offline"],status:person.status};
          const leader=person.key===topic.leaderWindowId;
          return <button key={person.key} disabled={!canSend || person.referenceOnly} title={person.name}
            onClick={()=>{
              close();
              void openChatRecipient(topic.id,[person.key],()=>notice("该 Agent 当前不可联系"));
            }}>
            <WorkstationCubicle agentId={person.key} engineId={view?.agent.engine} state={supervision} leader={leader} styleMode="minimal"/>
            <span>{person.name}</span><small data-status={supervision}>{status}</small>
          </button>;
        })}
      </section>}
      {section("待处理",pending)}
      {section("进行中",tasks)}
      {section("最近文件",files)}
      {!people.length && !pending.length && !tasks.length && !files.length && <p>暂无群动态</p>}
    </aside>
  </>;
}
