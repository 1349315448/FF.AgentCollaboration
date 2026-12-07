import {useEffect,useRef,useState,type FormEvent} from "react";
import {useWorkbench,type Topic,type WindowView} from "../../store/workbenchStore";
import {request} from "../../services/api";
import {toast} from "../../services/feedback";
import {collaborationDecisionLabel,canWithdrawGroupApplication,endGroupCollaboration,groupConnectionLabel,parseGroupShare,
  type GroupCollaborationEntry,type GroupCollaborationView,type GroupPolicy} from "../../services/permanentGroups";
import {copyText} from "../../services/clipboard";
import {LocalGroupLinks,GroupMembers} from "./LocalGroupLinks";
import {CommandAuthorizationBadge,CommandAuthorizationChoice} from "./CommandAuthorization";
import {openRemoteDetails,shareRtcNote,viewReturnContact,type Share} from "./Federation";
import "./groupCollaboration.css";

const policyDefaults:GroupPolicy={permissionMode:"read_only",quotaMode:"daily",quotaLimit:20,paused:false,allowUpload:true};
const available=(group:GroupCollaborationView)=>group.status!=="revoked"&&group.status!=="rejected";
const draftKey=(topic:string)=>"ff.group-invite."+topic;
function invitationOptions(topic:string):{expiresAt?:number|null;memberMode?:string;members:string[];policy:GroupPolicy;purpose:string}|null {
  try { return JSON.parse(localStorage.getItem(draftKey(topic))??"null"); }
  catch { return null; }
}

export function GroupCollaborationDialog({applicationSent}:{applicationSent:(topic:string,id:string)=>void}) {
  const {topic,snapshot}=useWorkbench();
  const dialog=useRef<HTMLDialogElement>(null);
  const [selected,select]=useState<string>();
  const [member,setMember]=useState<string>();
  const [tab,setTab]=useState<"local"|"external"|"people">("local");
  const [own,setOwn]=useState("");
  const [action,setAction]=useState<GroupCollaborationEntry["action"]>("manage");
  const [initialLink,setInitialLink]=useState("");
  const [opening,setOpening]=useState(0);
  useEffect(()=>{
    const open=(event:Event)=>{
      const detail=(event as CustomEvent<{id?:string;tab:"local"|"external"|"people";member?:string;entry?:GroupCollaborationEntry}>).detail;
      select(detail.id);setMember(detail.member);setTab(detail.tab);setOwn(detail.entry?.topicId??topic?.id??"");
      setAction(detail.entry?.action??"manage");setInitialLink(detail.entry?.link??"");setOpening(value=>value+1);
      if (!dialog.current?.open) dialog.current?.showModal();
    };
    window.addEventListener("ff:group-collaboration",open);
    return ()=>window.removeEventListener("ff:group-collaboration",open);
  },[topic?.id]);
  const groups=snapshot?.federation?.groups??[];
  const presence=snapshot?.federation?.presence;
  const link=groups.find(group=>group.id===selected);
  const ownGroups=snapshot?.topics.filter(item=>item.status==="active")??[];
  const current=link?snapshot?.topics.find(item=>item.id===link.topic):
    ownGroups.find(item=>item.id===own)??ownGroups[0];
  const visible=groups.filter(group=>group.topic===current?.id);
  const pending=visible.filter(group=>!group.requester&&group.status==="pending");
  const sorted=[...pending,...visible.filter(group=>available(group)&&!pending.includes(group)),...visible.filter(group=>!available(group))];
  const close=()=>dialog.current?.close();
  const start=(next:"share"|"join")=>{
    if(link)setOwn(link.topic);
    select(undefined);setMember(undefined);setInitialLink("");setAction(next);
  };
  return <dialog ref={dialog} id="group-collaboration-dialog" aria-labelledby="group-collaboration-title" closedby="any">
    <header className="dialog-header"><h2 id="group-collaboration-title">协作</h2>
      <button type="button" className="icon-button" aria-label="关闭协作" onClick={close}>×</button>
    </header>
    <div className="group-collab-body">
      <nav className="group-collab-tabs" aria-label="协作类别">
        <button type="button" className="text-button" aria-pressed={tab==="local"} onClick={()=>setTab("local")}>本机协作</button>
        <button type="button" className="text-button" aria-pressed={tab==="external"} onClick={()=>setTab("external")}>外部协作{pending.length>0&&<small>{pending.length} 待审</small>}</button>
        <button type="button" className="text-button" aria-pressed={tab==="people"} onClick={()=>setTab("people")}>协作成员</button>
      </nav>
      {tab==="local" ? current&&<LocalGroupLinks key={current.id+opening} topic={current} done={close}/> : tab==="people" ?
        current&&<CooperationPeople topic={current.id} close={close}/> : <>
        <nav className="group-collab-list" aria-label="外部协作操作">
          <button type="button" className="button" aria-pressed={!selected&&action==="share"} onClick={()=>start("share")}>＋ 分享协作</button>
          <button type="button" className="button" aria-pressed={!selected&&action==="join"} onClick={()=>start("join")}>＋ 加入协作</button>
        </nav>
        {!link&&ownGroups.length>1&&<label className="group-collab-own">我的小组
          <select value={current?.id??""} onChange={e=>{setOwn(e.target.value);setMember(undefined);select(undefined);}}>
            {ownGroups.map(group=><option key={group.id} value={group.id} title={group.project}>{group.name}{!group.leaderWindowId&&" · 待设组长"}</option>)}
          </select>
        </label>}
        {sorted.length>0&&<nav aria-label="外部协作记录" className="group-collab-list group-collab-records">
          {sorted.map(group=>
            <button key={group.id} type="button" className="text-button" aria-pressed={selected===group.id} onClick={()=>select(group.id)}>
              <span>{group.remote.name||group.user||"外部小组"}</span><small>{collaborationDecisionLabel(group)}
                {group.status==="approved"?" · "+groupConnectionLabel(group,presence?.[group.id]):""}
                <CommandAuthorizationBadge group={group}/></small>
            </button>)}
        </nav>}
        {action==="manage"&&!selected?<p>{visible.length?"选择一条协作记录查看详情。":"暂无外部协作。"}</p>:
          selected&&!link?<p role="status">正在加载协作记录…</p>:current&&(link||current.leaderWindowId)?
          <GroupCollabForm key={opening+":"+(link?link.id+":"+link.status:current.id+":"+action)} action={action==="join"?"join":"share"} topic={current} group={link} suggested={member}
            roster={snapshot?.windows??[]} presence={link&&presence?.[link.id]} initialLink={initialLink}
            joined={id=>{close();applicationSent(current.id,id);}}/>:
          <p>请先为进行中的小组设置组长。</p>}
      </>}
    </div>
  </dialog>;
}

function CooperationPeople({topic,close}:{topic:string;close:()=>void}) {
  const {snapshot,rosters}=useWorkbench();
  const ids=new Set(rosters.get(topic)?.members.map(view=>view.agent.id));
  const contacts=snapshot?.federation?.contacts?.filter(contact=>ids.has(contact.windowId))??[];
  const remotes=snapshot?.federation?.remotes.filter(remote=>remote.topicId===topic)??[];
  if (!contacts.length && !remotes.length) return <p>暂无协作用户或外部 Agent。</p>;
  return <div className="group-collab-list" aria-label="本组协作用户">
    {contacts.map(contact=><button key={contact.id} type="button" className="ui-button ui-button--ghost"
      onClick={()=>{close();viewReturnContact(contact.id);}}>@{contact.name}<small>{contact.nodeName}</small></button>)}
    {remotes.map(remote=><button key={remote.id} type="button" className="ui-button ui-button--ghost"
      onClick={()=>{close();openRemoteDetails(remote.id,topic);}}>@{remote.agentName}<small>{remote.nodeName}</small></button>)}
  </div>;
}

function GroupCollabForm({action,topic,group,suggested,roster,joined,presence,initialLink}:{suggested?:string;action:"share"|"join";topic:Topic;group?:GroupCollaborationView;roster:WindowView[];presence?:string;initialLink:string;
    joined:(id:string)=>void}) {
  const incoming=!!group&&!group.requester&&group.status==="pending";
  const [preset]=useState(()=>{
    if (!incoming) return null;
    if (group.proposal) return group.proposal;
    const saved=invitationOptions(topic.id);
    return incoming && saved?.purpose!==group?.purpose ? null : saved;
  });
  const creating=!group&&action==="share";
  const [link,setLink]=useState(initialLink),[purpose,setPurpose]=useState(()=>parseGroupShare(initialLink)?.purpose??""),[busy,setBusy]=useState(false);
  const suggestedId=incoming?group?.suggestedMember:!group?suggested:undefined;
  const [members,setMembers]=useState<string[]>(suggestedId?[suggestedId]:preset?.members??group?.configuredMembers??group?.members??[]);
  const [memberMode,setMemberMode]=useState(suggestedId?"selected":preset?(preset.memberMode??"selected"):incoming?"all":group?(group.memberMode==="all"?"all":"selected"):"all");
  const [policy,setPolicy]=useState<GroupPolicy>(preset?.policy??group?.policy??policyDefaults);
  const [commandAuthorized,setCommandAuthorized]=useState(group?.policy.commandAuthorized===true);
  const changingCommand=!!group && !incoming && commandAuthorized!==(group.policy.commandAuthorized===true);
  const [expires,setExpires]=useState(()=>{
    const time=preset?.expiresAt??group?.expiresAt;
    if(!time) return "";
    const date=new Date(time*1000);
    return new Date(date.getTime()-date.getTimezoneOffset()*60000).toISOString().slice(0,16);
  });
  const [confirmWrite,setConfirmWrite]=useState(group?.policy.permissionMode==="read_write");
  const [feedback,setFeedback]=useState("");
  const [share,setShare]=useState<Share>();
  const [confirmRestart,setConfirmRestart]=useState(false);
  const [connection,setConnection]=useState<""|"direct"|"rtc">("");
  const [createdInvite,setCreatedInvite]=useState("");
  const inviteRevision=useRef(0);
  const preview=!group&&!creating?parseGroupShare(link):null;
  const editable=(!group||incoming||group.policy.status==="approved"&&available(group)&&!canWithdrawGroupApplication(group))
    && topic.status==="active" && !!topic.leaderWindowId;
  const selectedProposal=incoming && group.proposal?.memberMode==="selected" ? group.proposal.members : undefined;
  const eligibleRoster=roster.filter(({agent})=>
    (!agent.dedicatedReadOnly || creating&&agent.id===topic.leaderWindowId) &&
    (!selectedProposal || selectedProposal.includes(agent.id)));
  const leader=roster.find(view=>view.agent.id===topic.leaderWindowId);
  const route="/peers/windows/"+topic.leaderWindowId;
  const restricted=share?.dedicatedReadOnly;
  const write=policy.permissionMode==="read_write";
  useEffect(()=>{
    if (!creating) return;
    const controller=new AbortController();
    void request<Share>(route,{signal:controller.signal}).then(setShare,error=>{
      if(!controller.signal.aborted) setFeedback((error as Error).message);
    });
    return ()=>controller.abort();
  },[creating,route]);
  function invalidateInvite() {
    inviteRevision.current++;
    setCreatedInvite("");
    setFeedback("");
  }
  async function commit(event:FormEvent,decision=group?(incoming?"approve":"configure"):"approve") {
    event.preventDefault();
    if (busy) return;
    setBusy(true);
    setFeedback("");
    const selection={memberMode,commandAuthorized,expiresAt:expires?Math.floor(new Date(expires).getTime()/1000):null,
      suggestedMember:preview?.suggestedMember??undefined,
      members:memberMode==="selected"?members.filter(id=>eligibleRoster.some(view=>view.agent.id===id&&view.agent.topicId===topic.id)):[],
      policy:{...policy,action:decision,confirmWrite}};
    try {
      if (group && decision==="revoke") {
        const withdraw=canWithdrawGroupApplication(group);
        if (await endGroupCollaboration(group)) toast(withdraw?"已撤回申请。":"已解除协作。","success");
        return;
      }
      if (editable && !changingCommand && decision!=="reject" && decision!=="revoke" && memberMode==="selected" && !selection.members.length) throw new Error("请选择参与合作的 Agent。");
      if (group) {
        await request("/peers/groups/"+group.id,{method:"PUT",body:selection});
        setFeedback("已保存");
      } else if (creating) {
        const revision=inviteRevision.current;
        setCreatedInvite("");
        if (!connection) throw new Error("请选择连接方式。");
        const current=await request<Share>(route);
        setShare(current);
        if (current.dedicatedReadOnly&&!confirmRestart) throw new Error("请确认退出专用审阅模式。");
        if (!(connection==="rtc"?current.rtc:current.direct)) throw new Error("所选连接不可用，请检查节点或信令设置。");
        if (!current.enabled||current.dedicatedReadOnly||write&&current.permissionMode!=="read_write") {
          setShare(await request<Share>(route,{method:"PUT",body:{enabled:true,dedicatedReadOnly:false,
            permissionMode:write?"read_write":current.permissionMode,confirmWrite:write?confirmWrite:current.permissionMode==="read_write",
            restartTerminal:current.dedicatedReadOnly&&leader?.agent.online?leader.terminal:null}}));
        }
        const shared=await request<{link:string}>(route+"/group-share",{method:"POST",body:{connection,selection}});
        if (inviteRevision.current!==revision) return;
        const invite=new URL(shared.link);
        invite.searchParams.set("ffGroup",topic.name);
        invite.searchParams.set("ffPurpose",purpose.trim());
        if(memberMode==="selected" && selection.members.length===1) invite.searchParams.set("ffMember",selection.members[0]);
        setCreatedInvite(invite.href);
        setFeedback(connection==="rtc"?"链接有效期 15 分钟。":"");
      } else {
        if (!preview) throw new Error("请粘贴有效的协作链接。");
        const result=await request<{id:string}>("/peers/groups",{method:"POST",body:{topicId:topic.id,link:preview.url,purpose,selection}});
        joined(result.id);
      }
    } catch(error) {
      const message=(error as Error).message;
      if (decision==="revoke") toast(message,"error");
      else setFeedback(message);
    }
    finally { setBusy(false); }
  }
  return <form className="group-collab-form" onChangeCapture={creating?invalidateInvite:undefined} onSubmit={event=>void commit(event)}>
    <strong>{topic.name}{group?.remote.name?" ↔ "+group.remote.name:""}</strong>
    {!group?<>{!creating&&<><label>协作链接<input required value={link} placeholder="ffcp://…" onChange={event=>{
      const value=event.target.value;
      const oldPurpose=parseGroupShare(link)?.purpose??"";
      setLink(value);if (!purpose||purpose===oldPurpose) setPurpose(parseGroupShare(value)?.purpose??"");
    }} autoComplete="off"/></label>
      {preview&&<div className="group-collab-summary">对方 · {preview.name}　连接方式 · {preview.transport}</div>}</>}
      <label>合作用途<input required maxLength={300} value={purpose} onChange={event=>setPurpose(event.target.value)}/></label>
      {creating&&<label>连接方式<select required value={connection} onChange={event=>{setConnection(event.target.value as ""|"direct"|"rtc");setFeedback("");}}>
        <option value="" disabled>请选择连接方式</option>
        <option value="direct" disabled={!share?.direct}>直连</option><option value="rtc" disabled={!share?.rtc}>跨内网</option>
      </select></label>}
      {creating&&share&&!share.rtc&&<small>{shareRtcNote(share.rtcBlockReason)}</small>}
      {creating&&share&&!share.enabled&&<p className="group-collab-summary">生成链接时会开启本组组长的外部分享，协作仍需审核。</p>}
      {creating&&share&&!share.direct&&!share.rtc&&<p className="group-collab-summary">请先在工作台设置中配置联邦节点或信令服务器。</p>}
      {creating&&restricted&&<label className="group-collab-check"><input type="checkbox" required checked={confirmRestart}
        onChange={e=>setConfirmRestart(e.target.checked)}/>退出专用审阅模式{leader?.agent.online?"并重启组长终端，当前任务将中断":""}</label>}
      {creating&&share?.enabled&&write&&share.permissionMode!=="read_write"&&
        <p className="group-collab-summary">生成链接时会更新组长的外部分享权限，以便审核时允许修改。</p>}
      {createdInvite&&<label>生成的协作链接<input readOnly value={createdInvite} onFocus={event=>event.target.select()}/></label>}</>:
      <div className="group-collab-summary"><span>{collaborationDecisionLabel(group)}　连接 · {groupConnectionLabel(group,presence)}</span>
        <CommandAuthorizationBadge group={group}/>
        {group.needsInvitation&&<p>请对方重新分享链接，再通过「加入协作」粘贴，原协作记录会保留。</p>}
        <p>{group.purpose}</p>{group.remote.members.length>0&&<p>对方参与成员 · {group.remote.members.map(member=>"@"+member.name).join("、")}</p>}
        {group.remoteQuota?.remaining!=null&&<small>对端剩余 {group.remoteQuota.remaining} 次</small>}</div>}
    {editable&&<>
      {group&&<CommandAuthorizationChoice checked={commandAuthorized} onChange={setCommandAuthorized} disabled={busy}/>}
      {changingCommand&&<small>保存后生效，原协作配置会保留。</small>}
      <GroupMembers topic={topic} roster={eligibleRoster} selected={members} mode={memberMode} onMode={setMemberMode} onChange={setMembers}
        label={creating?"分享成员":undefined} disabled={busy||changingCommand||commandAuthorized&&!incoming} selectedOnly={!!selectedProposal}/>
      <details className="group-collab-policy" open={policy.permissionMode==="read_write"||undefined}>
        <summary>权限与配额</summary>
      <fieldset disabled={changingCommand}><legend>接收对方消息的权限</legend>
        <div className="group-collab-quota"><label>权限<select value={policy.permissionMode} onChange={event=>{setConfirmWrite(false);setPolicy({...policy,permissionMode:event.target.value});}}>
          <option value="read_only">只读审阅</option><option value="read_write">允许修改</option></select></label>
          <label>次数配额<select disabled={commandAuthorized&&!incoming} value={policy.quotaMode} onChange={event=>setPolicy({...policy,quotaMode:event.target.value})}>
            <option value="daily">每日</option><option value="hourly">每小时</option><option value="total">总次数</option><option value="unlimited">不限次数</option></select></label>
          {policy.quotaMode!=="unlimited"&&<label>上限<input type="number" min={1} required disabled={commandAuthorized&&!incoming} value={policy.quotaLimit??""}
            onChange={event=>setPolicy({...policy,quotaLimit:event.target.valueAsNumber||null})}/></label>}
        </div>
        {policy.permissionMode==="read_write"&&<label className="group-collab-check"><input type="checkbox" required checked={confirmWrite}
          onChange={event=>setConfirmWrite(event.target.checked)}/>确认允许对方提出修改任务</label>}
        <label>合作截止时间（可选）<input type="datetime-local" value={expires} onChange={e=>setExpires(e.target.value)}/></label>
        <div className="group-collab-checks"><label><input type="checkbox" disabled={commandAuthorized&&!incoming} checked={policy.allowUpload}
          onChange={event=>setPolicy({...policy,allowUpload:event.target.checked})}/>允许附件</label>
          {group&&!incoming&&<label><input type="checkbox" checked={policy.paused}
            onChange={event=>setPolicy({...policy,paused:event.target.checked})}/>暂停协作</label>}</div>
      </fieldset>
      </details>
    </>}
    <div className="group-collab-actions">
      <span role="status">{feedback}</span>
      {createdInvite&&<button type="button" className="button" disabled={busy} onClick={()=>void copyText(createdInvite)
        .then(()=>setFeedback("协作链接已复制。")).catch(error=>setFeedback(error.message))}>复制链接</button>}
      {group&&available(group)&&topic.status==="active"&&<button className="ui-button ui-button--danger" type="button" disabled={busy}
        onClick={event=>void commit(event,incoming?"reject":"revoke")}>
        {incoming?"拒绝":canWithdrawGroupApplication(group)?"撤回申请":"解除协作"}
      </button>}
      {editable&&<button type="submit" className="button primary" disabled={busy||(creating&&!connection)}>
        {!group?(creating?"生成协作链接":"提交协作申请"):incoming?"同意协作":"保存"}
      </button>}
    </div>
  </form>;
}
