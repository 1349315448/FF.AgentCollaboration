import {useEffect,useRef,useState,type FormEvent} from "react";
import {useWorkbench,type Topic,type WindowView} from "../../store/workbenchStore";
import {request} from "../../services/api";
import {confirmAction,toast} from "../../services/feedback";
import {groupStates,groupConnectionLabel,openGroupCollaboration,type GroupCollaborationEntry,type GroupCollaborationView,type GroupPolicy} from "../../services/permanentGroups";
import {copyText} from "../../services/clipboard";
import {LocalGroupLinks,GroupMembers} from "./LocalGroupLinks";
import {openRemoteDetails,openShareSettings,viewReturnContact} from "./Federation";
import "./groupCollaboration.css";

const policyDefaults:GroupPolicy={permissionMode:"read_only",quotaMode:"daily",quotaLimit:20,paused:false,allowUpload:true};
const available=(group:GroupCollaborationView)=>group.status!=="revoked"&&group.status!=="rejected";
const draftKey=(topic:string)=>"ff.group-invite."+topic;
function invitationOptions(topic:string):{expiresAt?:number|null;memberMode?:string;members:string[];policy:GroupPolicy;purpose:string}|null {
  try { return JSON.parse(localStorage.getItem(draftKey(topic))??"null"); }
  catch { return null; }
}

function invitationPreview(value:string) {
  try {
    const url=new URL(value.trim());
    if (url.protocol!=="ffcp:" || !["/share/","/signal/"].some(prefix=>url.pathname.startsWith(prefix))) return null;
    const name=url.searchParams.get("ffGroup")?.slice(0,100);
    const purpose=url.searchParams.get("ffPurpose")?.slice(0,300);
    const suggestedMember=url.searchParams.get("ffMember")??(!name?url.searchParams.get("window"):null);
    url.searchParams.delete("ffMember");
    url.searchParams.delete("ffGroup");url.searchParams.delete("ffPurpose");
    return {url:url.href,name,purpose,suggestedMember};
  } catch {return null;}
}

export function GroupCollaborationDialog() {
  const {topic,snapshot}=useWorkbench();
  const dialog=useRef<HTMLDialogElement>(null);
  const [selected,select]=useState<string>();
  const [member,setMember]=useState<string>();
  const [tab,setTab]=useState<"local"|"external"|"people">("local");
  const [own,setOwn]=useState("");
  const [action,setAction]=useState<GroupCollaborationEntry["action"]>("invite");
  const [scoped,setScoped]=useState(false);
  const [opening,setOpening]=useState(0);
  useEffect(()=>{
    const open=(event:Event)=>{
      const detail=(event as CustomEvent<{id?:string;tab:"local"|"external"|"people";member?:string;entry?:GroupCollaborationEntry}>).detail;
      select(detail.id);setMember(detail.member);setTab(detail.tab);setOwn(detail.entry?.topicId??topic?.id??"");
      setAction(detail.entry?.action??"invite");setScoped(!!detail.entry);setOpening(value=>value+1);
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
  const visible=groups.filter(group=>group.topic===current?.id&&available(group));
  const pending=visible.filter(group=>!group.requester&&group.status==="pending");
  const close=()=>dialog.current?.close();
  const start=(next:"invite"|"join")=>{if(link)setOwn(link.topic);select(undefined);setAction(next);};
  return <dialog ref={dialog} id="group-collaboration-dialog" aria-labelledby="group-collaboration-title" closedby="any">
    <header className="dialog-header"><h2 id="group-collaboration-title">小组合作</h2>
      <button type="button" className="icon-button" aria-label="关闭小组合作" onClick={close}>×</button>
    </header>
    <div className="group-collab-body">
      {(!scoped||action!=="invite")&&<nav className="group-collab-tabs" aria-label="合作范围">
        <button type="button" className="text-button" aria-pressed={tab==="local"} onClick={()=>setTab("local")}>本机小组</button>
        <button type="button" className="text-button" aria-pressed={tab==="external"} onClick={()=>setTab("external")}>外部小组{pending.length>0&&<small>{pending.length}</small>}</button>
        {action==="manage"&&<button type="button" className="text-button" aria-pressed={tab==="people"} onClick={()=>setTab("people")}>协作用户</button>}
      </nav>}
      {tab==="local" ? current&&<LocalGroupLinks key={current.id+opening} topic={current} done={close}/> : tab==="people" ?
        current&&<CooperationPeople topic={current.id} close={close}/> : <>
        {!scoped&&<nav className="group-collab-list" aria-label="外部合作操作">
          <button type="button" className="text-button" aria-pressed={!link&&action==="invite"} onClick={()=>start("invite")}>创建邀请</button>
          <button type="button" className="text-button" aria-pressed={!link&&action==="join"} onClick={()=>start("join")}>接受邀请</button>
        </nav>}
        {!scoped&&!link&&ownGroups.length>0&&<label className="group-collab-own">我的小组
          <select value={current?.id??""} onChange={e=>{setOwn(e.target.value);select(undefined);}}>
            {ownGroups.map(group=><option key={group.id} value={group.id} title={group.project}>{group.name}{!group.leaderWindowId&&" · 待设组长"}</option>)}
          </select>
        </label>}
        {(!scoped||action==="manage")&&visible.length>0&&<nav aria-label="外部合作记录" className="group-collab-list">
          {[...pending,...visible.filter(group=>!pending.some(item=>item.id===group.id))].map(group=>
            <button key={group.id} type="button" className="text-button" aria-pressed={selected===group.id} onClick={()=>select(group.id)}>
              {[group.remote.name,group.user].filter(Boolean).join(" · ")||"外部小组"}<small>{groupStates[group.status]} · {groupConnectionLabel(group,presence?.[group.id])}</small>
            </button>)}
        </nav>}
        {action==="manage"&&!selected?<p>{visible.length?"选择一条合作记录查看。":"暂无外部小组合作。"}</p>:
          selected&&!link?<p role="status">正在加载合作记录…</p>:current&&current.status==="active"&&current.leaderWindowId?
          <GroupCollabForm key={opening+":"+(link?.id??current.id+":"+action)} action={action==="join"?"join":"invite"} topic={current} group={link} suggested={member}
            fullGroup={scoped&&!link} roster={snapshot?.windows??[]} presence={link&&presence?.[link.id]}
            done={id=>{if(scoped&&action!=="manage")close();else select(id);}}
            shareSettings={()=>{close();openShareSettings(current.leaderWindowId!);}}/>:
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

function GroupCollabForm({action,topic,group,suggested,fullGroup,roster,done,shareSettings,presence}:{suggested?:string;fullGroup:boolean;action:"invite"|"join";topic:Topic;group?:GroupCollaborationView;roster:WindowView[];presence?:string;
    done:(id?:string)=>void;shareSettings:()=>void}) {
  const incoming=!!group&&!group.requester&&group.status==="pending";
  const [preset]=useState(()=>{
    if (!incoming) return null;
    const saved=invitationOptions(topic.id);
    return incoming && saved?.purpose!==group?.purpose ? null : saved;
  });
  const creating=!group&&action==="invite";
  const [link,setLink]=useState(""),[purpose,setPurpose]=useState(creating?(preset?.purpose??""):""),[busy,setBusy]=useState(false);
  const suggestedId=incoming?group?.suggestedMember:!group?suggested:undefined;
  const [members,setMembers]=useState<string[]>(suggestedId?[suggestedId]:preset?.members??group?.members??[]);
  const [memberMode,setMemberMode]=useState(suggestedId?"selected":preset?(preset.memberMode??"selected"):incoming?"all":group?(group.memberMode==="all"?"all":"selected"):"all");
  const [policy,setPolicy]=useState<GroupPolicy>(preset?.policy??group?.policy??policyDefaults);
  const [expires,setExpires]=useState(()=>{
    const time=preset?.expiresAt??group?.expiresAt;
    if(!time) return "";
    const date=new Date(time*1000);
    return new Date(date.getTime()-date.getTimezoneOffset()*60000).toISOString().slice(0,16);
  });
  const [confirmWrite,setConfirmWrite]=useState(group?.policy.permissionMode==="read_write");
  const [feedback,setFeedback]=useState("");
  const [needsSharing,setNeedsSharing]=useState(false);
  const [connection,setConnection]=useState<""|"direct"|"rtc">("");
  const [createdInvite,setCreatedInvite]=useState("");
  const preview=!group&&!creating?invitationPreview(link):null;
  const editable=!group||incoming||group.policy.status==="approved"&&available(group);
  async function commit(event:FormEvent,decision=group?(incoming?"approve":"configure"):"approve") {
    event.preventDefault();
    if (busy) return;
    setBusy(true);
    setFeedback("");
    const selection={memberMode:fullGroup?"all":memberMode,expiresAt:expires?Math.floor(new Date(expires).getTime()/1000):null,
      suggestedMember:fullGroup?undefined:preview?.suggestedMember??undefined,
      members:fullGroup?[]:members.filter(id=>roster.some(view=>view.agent.id===id&&view.agent.topicId===topic.id)),policy:{...policy,action:decision,confirmWrite}};
    try {
      if (decision==="revoke" && !await confirmAction("解除与此小组的合作？", {title:"解除协作", confirmLabel:"解除", danger:true})) return;
      if (editable && decision!=="reject" && decision!=="revoke" && memberMode==="selected" && !selection.members.length) throw new Error("请选择参与合作的 Agent。");
      if (group) {
        await request("/peers/groups/"+group.id,{method:"PUT",body:selection});
        if (decision==="revoke") toast("已解除小组协作。","success");
        if (decision==="reject"||decision==="revoke") done(undefined);
        else setFeedback("已保存");
      } else if (creating) {
        setCreatedInvite("");
        if (!connection) throw new Error("请选择连接方式。");
        localStorage.setItem(draftKey(topic.id),JSON.stringify({memberMode,expiresAt:selection.expiresAt,members:selection.members,policy,purpose:purpose.trim()}));
        const route="/peers/windows/"+topic.leaderWindowId;
        const share=await request<{enabled:boolean;rtc:boolean;link:string|null;dedicatedReadOnly:boolean}>(route);
        if (!share.enabled) {setNeedsSharing(true);throw new Error("开启本组组长的外部分享后即可创建邀请。");}
        if (share.dedicatedReadOnly) {setNeedsSharing(true);throw new Error("请先关闭组长的专用审阅模式，再创建小组邀请。");}
        if (connection==="rtc" && !share.rtc) throw new Error("跨内网连接暂不可用，请检查信令设置。");
        const shared=connection==="rtc"?(await request<{link:string}>(route+"/signaling-invitation",{method:"POST"})).link:share.link;
        if (!shared) throw new Error("暂无可用连接，请检查工作台的节点地址或信令设置。");
        const invite=new URL(shared);
        // 名称和用途仅用于粘贴时预览。名单与权限在两端确认后由现有握手同步。
        invite.searchParams.set("ffGroup",topic.name);
        invite.searchParams.set("ffPurpose",purpose.trim());
        if(memberMode==="selected" && selection.members.length===1) invite.searchParams.set("ffMember",selection.members[0]);
        setCreatedInvite(invite.href);
        setFeedback(connection==="rtc"?"请在 15 分钟内发送给对方。":"");
      } else {
        if (!preview) throw new Error("请粘贴有效的小组邀请链接。");
        const result=await request<{id:string}>("/peers/groups",{method:"POST",body:{topicId:topic.id,link:preview.url,purpose,selection}});
        done(result.id);
      }
    } catch(error) {
      const message=(error as Error).message;
      if (decision==="revoke") toast(message,"error");
      else setFeedback(message);
    }
    finally { setBusy(false); }
  }
  return <form className="group-collab-form" onSubmit={event=>void commit(event)}>
    <strong>{topic.name}{group?.remote.name?" ↔ "+group.remote.name:""}</strong>
    {!group?<>{!creating&&<><label>粘贴收到的邀请<input required value={link} onChange={event=>{
      const value=event.target.value;
      setLink(value);setPurpose(invitationPreview(value)?.purpose??"");
    }} autoComplete="off"/></label>
      {preview?.name&&<div className="group-collab-summary">邀请来源 · {preview.name}</div>}</>}
      <label>合作用途<input required maxLength={300} value={purpose} onChange={event=>{setPurpose(event.target.value);setCreatedInvite("");}}/></label>
      {creating&&<label>连接方式<select required value={connection} onChange={event=>{setConnection(event.target.value as ""|"direct"|"rtc");setCreatedInvite("");setFeedback("");}}>
        <option value="" disabled>请选择连接方式</option><option value="direct">直连</option><option value="rtc">跨内网</option>
      </select></label>}
      {createdInvite&&<label>小组邀请链接<input readOnly value={createdInvite} onFocus={event=>event.target.select()}/></label>}</>:
      <div className="group-collab-summary"><span>授权 · {group.status==="approved"?"已同意":groupStates[group.status]}　连接 · {groupConnectionLabel(group,presence)}</span>
        {group.needsInvitation&&<p>旧邀请已到期，尚未建立可续票的配对。请对方组长创建新邀请，再在上方「接受邀请」中粘贴，原合作记录会保留。</p>}
        <p>{group.purpose}</p>{group.remote.members.length>0&&<p>对方参与成员 · {group.remote.members.map(member=>"@"+member.name).join("、")}</p>}
        {group.remoteQuota?.remaining!=null&&<small>对端剩余 {group.remoteQuota.remaining} 次</small>}</div>}
    {editable&&fullGroup&&<p>全组参与。对方将在群聊中确认合作。</p>}
    {editable&&!fullGroup&&<>
      <GroupMembers topic={topic} roster={roster} selected={members} mode={memberMode} onMode={setMemberMode} onChange={setMembers} disabled={busy}/>
      <details className="group-collab-policy" open={policy.permissionMode==="read_write"||undefined}>
        <summary>权限与配额</summary>
      <fieldset><legend>接收对方消息的权限</legend>
        <div className="group-collab-quota"><label>权限<select value={policy.permissionMode} onChange={event=>{setConfirmWrite(false);setPolicy({...policy,permissionMode:event.target.value});}}>
          <option value="read_only">只读审阅</option><option value="read_write">允许修改</option></select></label>
          <label>次数配额<select value={policy.quotaMode} onChange={event=>setPolicy({...policy,quotaMode:event.target.value})}>
            <option value="daily">每日</option><option value="hourly">每小时</option><option value="total">总次数</option><option value="unlimited">不限次数</option></select></label>
          {policy.quotaMode!=="unlimited"&&<label>上限<input type="number" min={1} required value={policy.quotaLimit??""}
            onChange={event=>setPolicy({...policy,quotaLimit:event.target.valueAsNumber||null})}/></label>}
        </div>
        {policy.permissionMode==="read_write"&&<label className="group-collab-check"><input type="checkbox" required checked={confirmWrite}
          onChange={event=>setConfirmWrite(event.target.checked)}/>确认允许对方提出修改任务</label>}
        <label>合作截止时间（可选）<input type="datetime-local" value={expires} onChange={e=>setExpires(e.target.value)}/></label>
        <div className="group-collab-checks"><label><input type="checkbox" checked={policy.allowUpload}
          onChange={event=>setPolicy({...policy,allowUpload:event.target.checked})}/>允许附件</label>
          {group&&!incoming&&<label><input type="checkbox" checked={policy.paused}
            onChange={event=>setPolicy({...policy,paused:event.target.checked})}/>暂停协作</label>}</div>
      </fieldset>
      </details>
    </>}
    <div className="group-collab-actions">
      <span role="status">{feedback}</span>
      {needsSharing&&<button type="button" className="button" onClick={shareSettings}>打开组长分享设置</button>}
      {createdInvite&&<button type="button" className="button" disabled={busy} onClick={()=>void copyText(createdInvite)
        .then(()=>setFeedback("邀请已复制。")).catch(error=>setFeedback(error.message))}>复制链接</button>}
      {group&&available(group)&&<button className="ui-button ui-button--danger" type="button" disabled={busy}
        onClick={event=>void commit(event,incoming?"reject":"revoke")}>
        {incoming?"拒绝":"解除协作"}
      </button>}
      {editable&&<button type="submit" className="button primary" disabled={busy||(creating&&!connection)}>
        {!group?(creating?"生成小组邀请":fullGroup?"发送小组协作申请":"提交本组名单"):incoming?"确认合作":"保存"}
      </button>}
    </div>
  </form>;
}
