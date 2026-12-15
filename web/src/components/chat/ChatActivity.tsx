import { useEffect } from "react";
import { openChatRecipient } from "../../services/navigation";
import { engineLogoSvg } from "../../services/engineLogos";
import { useWorkbench, type Topic } from "../../store/workbenchStore";
import { WorkspaceIcon } from "../layout/WorkspaceIcon";
import { supervisionByActivity, supervisionStatus } from "../workspace/agentSupervision";
import { isAllCancelled, splitFollowupPrefix, type ChatPost, type ChatPresence, type ChatTarget } from "./chatModel";

type Entry = { post:ChatPost; label:string; meta:string };

function memberInitial(name:string) {
  const clean=name.replace(/^@/,"").trim();
  return clean ? Array.from(clean)[0] : "A";
}

export function ChatActivity({topic,posts,targets,presence,collapsed,drawer,close,canSend,notice}:{
  topic:Topic; posts:ChatPost[]; targets:ChatTarget[]; presence:Map<string,ChatPresence>; collapsed:boolean; drawer:boolean;
  close:()=>void; canSend:boolean; notice:(message:string)=>void;
}) {
  const {rosters,snapshot}=useWorkbench();
  const members=rosters.get(topic.id)?.members??[];
  const people=targets.filter(t=>t.kind==="agent" && t.groupId===topic.id+"/members")
    .sort((a,b)=>Number(b.key===topic.leaderWindowId)-Number(a.key===topic.leaderWindowId));
  const pending:Entry[]=[], liveTasks:Entry[]=[], offlineFollowup:Entry[]=[], files:Entry[]=[];

  for(const post of [...posts].reverse()){
    if (isAllCancelled(post)) continue;
    if(post.confirmation?.status==="pending") pending.push({post,label:post.confirmation.request.title,meta:post.sender});
    for(const auth of post.authorizations??[])
      if(auth.status==="pending") pending.push({post,label:auth.name,meta:"待授权"});
    const cleanText=splitFollowupPrefix(post.text).body.replace(/\s+/g," ").trim() || post.sender;
    const activeReceipts=post.receipts.filter(r=>!r.acknowledged && r.delivery!=="cancelled");
    const workingNames=activeReceipts.filter(r=>{
      const act=presence.get(r.target)?.activity;
      return (r.work==="working" || r.work==="replying") && act!=="offline" && act!=="finished";
    }).map(r=>r.name);
    if (workingNames.length) {
      liveTasks.push({post,label:cleanText,meta:workingNames.join("、")});
    }
    const followNames=activeReceipts.filter(r=>{
      const act=presence.get(r.target)?.activity;
      const offline=act==="offline" || act==="finished";
      const unfinished=r.work!=="completed" && r.work!=="replied";
      return unfinished && (offline || r.delivery==="pending" || r.delivery==="offered" || r.delivery==="delivery_uncertain" || !!r.stalledReason);
    }).map(r=>r.name);
    if (followNames.length && !workingNames.length) {
      offlineFollowup.push({post,label:cleanText,meta:followNames.join("、")});
    }
    for(const file of post.attachments)
      if(files.length<5) files.push({post,label:file.name,meta:post.sender});
  }

  useEffect(()=>{
    if(!drawer)return;
    const escape=(event:KeyboardEvent)=>{if(event.key==="Escape")close();};
    window.addEventListener("keydown",escape);
    return ()=>window.removeEventListener("keydown",escape);
  },[drawer,close]);

  function section(title:string,entries:Entry[],isFiles=false){
    if(!entries.length)return null;
    return <section><h3>{title} <small>{entries.length}</small></h3>
      {entries.map(({post,label,meta},index)=><button key={post.id+":"+index} title={label} onClick={()=>{
        close();
        document.querySelector('#group-chat [data-message="'+CSS.escape(post.id)+'"]')?.scrollIntoView({block:"center"});
      }}>
        {isFiles && <span className="chat-activity-file-icon" aria-hidden="true"><WorkspaceIcon name="docs"/></span>}
        <span>{label}</span><small>{meta}</small>
      </button>)}
    </section>;
  }

  return <>
    {drawer && <button className="activity-shade" aria-label="收起群动态" onClick={close}/>}
    <aside className="chat-activity" aria-label="群动态" data-collapsed={collapsed} data-drawer={drawer}>
      <header>群动态<button className="activity-small" onClick={close} aria-label="关闭群动态">×</button></header>
      {section("待处理",pending)}
      {section("实时进行中",liveTasks)}
      {section("离线待跟进",offlineFollowup)}
      {section("文件",files,true)}
      {people.length>0 && <section><h3>成员 <small>{people.length}</small></h3>
        {people.map(person=>{
          const view=members.find(w=>w.agent.id===person.key);
          const {supervision,status}=view ? supervisionStatus(view,snapshot) :
            {supervision:supervisionByActivity[person.activity??"offline"],status:person.status};
          const leader=person.key===topic.leaderWindowId;
          const logo=engineLogoSvg(view?.agent.engine);
          return <button key={person.key} className="chat-activity-member" disabled={!canSend || person.referenceOnly} title={person.name}
            onClick={()=>{
              close();
              void openChatRecipient(topic.id,[person.key],()=>notice("该 Agent 当前不可联系"));
            }}>
            <span className="chat-activity-avatar" data-status={supervision} data-leader={leader||undefined} data-logo={logo?"true":undefined} aria-hidden="true">
              {logo ? <span className="chat-activity-logo" dangerouslySetInnerHTML={{__html:logo}}/> : memberInitial(person.name)}
              <i className="chat-activity-dot"/>
            </span>
            <span className="chat-activity-name">{person.name}</span>
            <small className="chat-activity-state" data-status={supervision}>{status}</small>
          </button>;
        })}
      </section>}
      {!people.length && !pending.length && !liveTasks.length && !offlineFollowup.length && !files.length && <p>暂无群动态</p>}
    </aside>
  </>;
}
