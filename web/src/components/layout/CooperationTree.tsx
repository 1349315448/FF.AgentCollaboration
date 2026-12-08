import {useWorkbench,type Topic,type WindowView} from "../../store/workbenchStore";
import {groupLinkSides,includedMember} from "../../services/groupLinks";
import {groupStates,groupConnectionLabel,openGroupCollaboration} from "../../services/permanentGroups";
import {navigation,activityLabels,peerAgentPresence,peerPresence,remoteOnline,openChatRecipient} from "../../services/navigation";
import {openRemoteDetails,removeRemoteCapsule,removeReturnContact,viewReturnContact} from "../federation/Federation";
import {RevokeCooperation} from "../federation/RevokeCooperation";
import {AgentNavigationItem} from "./AgentNavigationItem";
import {RowActions} from "./RowActions";
import {WorkspaceIcon} from "./WorkspaceIcon";
import {request} from "../../services/api";

interface Member {
  id:string;
  name:string;
  activity:string;
  status:string;
  open:()=>void;
}
interface Cooperation {
  id:string;
  label:string;
  people:Member[];
  status?:string;
  direct?:boolean;
  owner?:string;
  open:()=>void;
  revoke?:()=>Promise<unknown>;
}

function Person({person,detail}:{person:Member;detail?:string}) {
  return <button type="button" className="tree-group-person ui-list-row" data-remote-id={person.id} data-activity={person.activity}
    title={["@"+person.name,detail,person.status].filter(Boolean).join(" · ")} onClick={person.open}>
    <span className="nav-dot"/><strong>@{person.name}</strong>{detail&&<small>{detail}</small>}
  </button>;
}

function GroupRelation({item}:{item:Cooperation}) {
  return <li className="tree-cooperation">
    <div className="tree-relation-row ui-list-row">
      <button type="button" className="tree-relation-name" data-collab-branch={item.id} onClick={item.open} title={item.label}>
        <WorkspaceIcon name="network"/><span>{item.label}</span>{item.status&&<small>{item.status}</small>}
      </button>
      {item.revoke&&<RevokeCooperation tree name={item.label} revoke={item.revoke}/>}
    </div>
    {item.people.length>0&&<ul className="tree-relation-members">{item.people.map(person=><li key={person.id}><Person person={person}/></li>)}</ul>}
  </li>;
}

export function CooperationTree({topic,members}:{topic:Topic;members:WindowView[]}) {
  const {snapshot,selectedTopicId,selectedAgentId}=useWorkbench();
  const cooperations:Cooperation[]=[];
  const localManager=()=>openGroupCollaboration(undefined,"local",undefined,{topicId:topic.id,action:"manage"});
  for (const link of groupLinkSides(snapshot?.groupLinks,topic.id)) {
    const other=snapshot?.topics.find(t=>t.id===link.id&&t.status==="active");
    if (!other) continue;
    const people=(snapshot?.windows??[]).filter(({agent})=>agent.topicId===link.id&&
      includedMember(link.peerMode,link.peerMembers,agent.id,!!agent.isLeader))
      .map(({agent,activity})=>({id:agent.id,name:agent.name,activity,status:activityLabels[activity],
        open:()=>openChatRecipient(topic.id,[agent.id],()=>navigation.selectAgent(other.id,agent.id))}));
    cooperations.push({id:link.id,label:other.name+" · 本机",people,open:localManager,
      direct:link.mode==="selected"&&link.members.length===1&&link.peerMode==="selected"&&people.length===1,
      owner:link.members[0],
      revoke:()=>request("/topics/"+topic.id+"/chat/links/"+other.id,{method:"DELETE"})});
  }
  for (const group of snapshot?.federation?.groups??[]) {
    if (group.topic!==topic.id||["revoked","rejected"].includes(group.status)) continue;
    const label=[group.remote.name,group.user].filter(Boolean).join(" · ")||"待确认的小组";
    const open=()=>openGroupCollaboration(group.id);
    const people=group.recipients.filter(person=>person.engine).map(person=>{
      const {activity,label:status}=peerAgentPresence(person.online,group.connected,person.activity);
      return {id:person.key,name:person.name,activity,status,open:()=>openChatRecipient(topic.id,[person.key],open)};
    });
    cooperations.push({id:group.id,label,people,open,
      direct:group.memberMode==="selected"&&group.members.length===1&&!!group.suggestedMember&&people.length===1,
      owner:group.members[0],
      status:group.status==="approved"?groupConnectionLabel(group,snapshot?.federation?.presence?.[group.id]):groupStates[group.status],
      revoke:group.policy.status==="approved"?()=>request("/peers/groups/"+group.id,{method:"PUT",
        body:{members:group.members,policy:{...group.policy,action:"revoke"}}}):undefined});
  }
  const active=topic.status==="active";
  const remotes=snapshot?.federation?.remotes.filter(remote=>remote.topicId===topic.id)??[];
  const contacts=snapshot?.federation?.contacts?.filter(contact=>members.some(view=>view.agent.id===contact.windowId))??[];
  const loaned=cooperations.filter(item=>item.direct);
  const groups=cooperations.filter(item=>!item.direct);
  return <ul className="tree-members">
    {members.map(view=><li key={view.agent.id}><AgentNavigationItem view={view} tree selected={selectedAgentId===view.agent.id}/></li>)}
    {remotes.map(remote=>{
      const detail=()=>openRemoteDetails(remote.id,remote.topicId);
      const {activity,label:status}=peerAgentPresence(remoteOnline(remote),remote.connected,remote.activity);
      return <li key={remote.id} className="tree-relation-row tree-capsule-row ui-list-row">
        <Person person={{id:remote.id,name:remote.agentName,activity,status,open:()=>openChatRecipient(topic.id,[remote.id],detail)}} detail={remote.nodeName}/>
        <RevokeCooperation tree name={"@"+remote.agentName+" · "+remote.nodeName}
          description="将从当前小组移除此 Agent。" revoke={()=>removeRemoteCapsule(remote)}/>
        <RowActions label={"@"+remote.agentName+"的协作操作"}><button type="button" onClick={detail}>协作详情</button></RowActions>
      </li>;
    })}
    {contacts.map(contact=>{
      const detail=()=>viewReturnContact(contact.id);
      return <li key={contact.id} data-loan-link={contact.id} className="tree-relation-row ui-list-row">
        <Person person={{id:contact.id,name:contact.name,activity:contact.online?"idle":"offline",
          status:peerPresence(contact.online,contact.connected),
          open:()=>openChatRecipient(topic.id,["grant:"+contact.grantId+":"+contact.id],detail)}} detail={contact.nodeName}/>
        {contact.canRemove&&<RevokeCooperation tree name={"@"+contact.name+" · "+contact.nodeName}
          description="此联系人将失去向当前 Agent 请求协作的权限。" revoke={()=>removeReturnContact(contact)}/>}
        <RowActions label={"@"+contact.name+"的协作操作"}><button type="button" onClick={detail}>协作详情</button></RowActions>
      </li>;
    })}
    {loaned.map(item=><li key={item.id} data-loan-link={item.id} data-cooperation-owner={item.owner} className="tree-relation-row ui-list-row">
      <Person person={item.people[0]} detail={item.label}/>
      {item.revoke&&<RevokeCooperation tree name={item.label} revoke={item.revoke}/>}
      <RowActions label={item.label+"的协作操作"}><button type="button" onClick={item.open}>协作详情</button></RowActions>
    </li>)}
    {active&&<li><button type="button" id={selectedTopicId===topic.id?"new-agent":undefined}
      className="ui-button ui-button--ghost ui-button--compact tree-add-member" onClick={()=>navigation.addAgent(topic.id)}>＋Agent</button></li>}
    {(active||groups.length>0)&&<li className="tree-cooperation-section">
      <div className="tree-cooperation-title"><span>协作小组</span>{active&&
        <button type="button" className="ui-button ui-button--ghost ui-button--compact" aria-label="＋协作小组"
          onClick={()=>openGroupCollaboration(undefined,"external",undefined,{topicId:topic.id,action:"join"})}>＋</button>}</div>
      <ul>{groups.map(item=><GroupRelation key={item.id} item={item}/>)}</ul>
    </li>}
  </ul>;
}
