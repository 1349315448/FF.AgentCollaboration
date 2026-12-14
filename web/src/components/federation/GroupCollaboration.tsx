import {useCallback,useEffect,useRef,useState,type FormEvent} from "react";
import {useWorkbench,type Topic,type WindowView} from "../../store/workbenchStore";
import {request} from "../../services/api";
import {pageId} from "../../services/workbenchPage";
import {toast} from "../../services/feedback";
import {collaborationDecisionLabel,canWithdrawGroupApplication,endGroupCollaboration,groupConnectionLabel,groupDirectionLabel,
  isOneWayClient,isOneWayProvider,parseGroupShare,
  type GroupCollaborationEntry,type GroupCollaborationView,type GroupPolicy,type ShareTemplate} from "../../services/permanentGroups";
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

type MainTab = "share" | "join" | "local" | "manage";
type ManageSub = "opened" | "joined" | "people";

function formatInviteExpiry(expiresAt?:number|null, connection?:string) {
  if (expiresAt==null) return connection==="direct" ? "直连 · 长期有效（停用前有效）" : "长期有效";
  const ms=expiresAt*1000;
  const time=new Date(ms).toLocaleTimeString([],{hour:"2-digit",minute:"2-digit"});
  return ms<=Date.now() ? `邀请已过期（${time}）` : `邀请有效期至 ${time}`;
}

function buildShareHref(rawLink:string, topicName:string, purpose:string, memberId?:string) {
  const invite=new URL(rawLink);
  invite.searchParams.set("ffGroup",topicName);
  if (purpose.trim()) invite.searchParams.set("ffPurpose",purpose.trim());
  if (memberId) invite.searchParams.set("ffMember",memberId);
  return invite.href;
}

export function GroupCollaborationDialog({applicationSent}:{applicationSent:(topic:string,id:string)=>void}) {
  const {topic,snapshot}=useWorkbench();
  const dialog=useRef<HTMLDialogElement>(null);
  const [selected,select]=useState<string>();
  const [member,setMember]=useState<string>();
  const [tab,setTab]=useState<MainTab>("manage");
  const [sub,setSub]=useState<ManageSub>("opened");
  const [own,setOwn]=useState("");
  const [initialLink,setInitialLink]=useState("");
  const [opening,setOpening]=useState(0);

  const groups=snapshot?.federation?.groups??[];
  const presence=snapshot?.federation?.presence;
  const link=groups.find(group=>group.id===selected);
  const ownGroups=snapshot?.topics.filter(item=>item.status==="active")??[];
  const current=link?snapshot?.topics.find(item=>item.id===link.topic):
    ownGroups.find(item=>item.id===own)??ownGroups[0];

  useEffect(()=>{
    const open=(event:Event)=>{
      const detail=(event as CustomEvent<{id?:string;tab:"local"|"external"|"people";member?:string;entry?:GroupCollaborationEntry}>).detail;
      select(detail.id);
      setMember(detail.member);
      setOwn(detail.entry?.topicId??topic?.id??"");
      setInitialLink(detail.entry?.link??"");
      if (detail.tab==="local") setTab("local");
      else if (detail.tab==="people") { setTab("manage"); setSub("people"); }
      else if (detail.id) {
        setTab("manage");
        const target=(snapshot?.federation?.groups??[]).find(g=>g.id===detail.id);
        setSub(target && (isOneWayClient(target) || target.requester && !isOneWayProvider(target)) ? "joined" : "opened");
      } else if (detail.entry?.action==="share") setTab("share");
      else if (detail.entry?.action==="join") setTab("join");
      else { setTab("manage"); setSub("opened"); }
      setOpening(value=>value+1);
      if (!dialog.current?.open) dialog.current?.showModal();
    };
    window.addEventListener("ff:group-collaboration",open);
    return ()=>window.removeEventListener("ff:group-collaboration",open);
  },[topic?.id, snapshot?.federation?.groups]);

  const visible=groups.filter(group=>group.topic===current?.id);
  const pending=visible.filter(group=>!group.requester&&group.status==="pending");
  const openedGroups=visible.filter(group=>!isOneWayClient(group) && (!group.requester || isOneWayProvider(group) || group.memberMode==="all" || group.memberMode==="selected"));
  const joinedGroups=visible.filter(group=>isOneWayClient(group) || group.requester);
  const sortList=(items:GroupCollaborationView[])=>{
    const p=items.filter(g=>!g.requester&&g.status==="pending");
    return [...p,...items.filter(g=>available(g)&&!p.includes(g)),...items.filter(g=>!available(g))];
  };
  const close=()=>dialog.current?.close();

  const legacyCount=(snapshot?.federation?.contacts?.length ?? 0)+(snapshot?.federation?.remotes?.filter(r=>r.topicId===current?.id).length ?? 0);

  return <dialog ref={dialog} id="group-collaboration-dialog" className="ui-dialog" aria-labelledby="group-collaboration-title" closedby="any">
    <header className="dialog-header"><h2 id="group-collaboration-title">协作</h2>
      <button type="button" className="icon-button" aria-label="关闭协作" onClick={close}>×</button>
    </header>
    <div className="group-collab-body">
      <nav className="group-collab-tabs" aria-label="协作功能">
        <button type="button" className="text-button" aria-pressed={tab==="share"} onClick={()=>{select(undefined);setTab("share");}}>开放我的 Agent</button>
        <button type="button" className="text-button" aria-pressed={tab==="join"} onClick={()=>{select(undefined);setTab("join");}}>接入外部 Agent</button>
        <button type="button" className="text-button" aria-pressed={tab==="local"} onClick={()=>setTab("local")}>关联本机小组</button>
        <button type="button" className="text-button" aria-pressed={tab==="manage"} onClick={()=>setTab("manage")}>协作管理{pending.length>0&&<small>{pending.length} 待审</small>}</button>
      </nav>

      {tab!=="local" && !link && ownGroups.length>1 && <label className="group-collab-own">当前小组
        <select value={current?.id??""} onChange={e=>{setOwn(e.target.value);setMember(undefined);select(undefined);}}>
          {ownGroups.map(group=><option key={group.id} value={group.id} title={group.project}>{group.name}{!group.leaderWindowId&&" · 待设组长"}</option>)}
        </select>
      </label>}

      {tab==="local" && current && <LocalGroupLinks key={current.id+opening} topic={current} done={close}/>}

      {tab==="share" && current && (current.leaderWindowId ?
        <OpenAgentShareForm key={opening+":"+current.id+":"+(member??"")} topic={current} suggested={member} roster={snapshot?.windows??[]}/> :
        <p className="group-collab-summary">请先为「{current.name}」设置组长后再开放 Agent。</p>)}

      {tab==="join" && current && (current.leaderWindowId ?
        <JoinExternalForm key={opening+":"+current.id+":"+initialLink} topic={current} initialLink={initialLink}
          joined={id=>{close();applicationSent(current.id,id);}}/> :
        <p className="group-collab-summary">请先为「{current.name}」设置组长后再接入外部 Agent。</p>)}

      {tab==="manage" && current && <>
        <nav className="group-collab-list" aria-label="协作管理分类">
          <button type="button" className="button compact" aria-pressed={sub==="opened"} onClick={()=>{select(undefined);setSub("opened");}}>
            我开放的 {openedGroups.length>0 && <small>{openedGroups.length}</small>}
          </button>
          <button type="button" className="button compact" aria-pressed={sub==="joined"} onClick={()=>{select(undefined);setSub("joined");}}>
            我接入的 {joinedGroups.length>0 && <small>{joinedGroups.length}</small>}
          </button>
          {legacyCount>0 && <button type="button" className="button compact" aria-pressed={sub==="people"} onClick={()=>{select(undefined);setSub("people");}}>
            旧协作成员 <small>{legacyCount}</small>
          </button>}
        </nav>

        {sub==="people" ? <CooperationPeople topic={current.id} close={close}/> : <>
          {sub==="opened" && !selected && <ShareTemplatesSection topic={current} roster={snapshot?.windows??[]}/>}

          {(()=>{
            const list=sortList(sub==="opened" ? openedGroups : joinedGroups);
            if (!list.length) return <p className="group-collab-summary">{sub==="opened" ? "暂无已开放的外部协作连接。" : "暂无已接入的外部 Agent。"}</p>;
            return <nav aria-label="协作连接列表" className="group-collab-list group-collab-records">
              {list.map(group=><button key={group.id} type="button" className="text-button" aria-pressed={selected===group.id} onClick={()=>select(group.id)}>
                <span>{group.remote.name||group.user||"外部小组"} <small>({groupDirectionLabel(group)})</small></span>
                <small>{collaborationDecisionLabel(group)}
                  {group.status==="approved"?" · "+groupConnectionLabel(group,presence?.[group.id]):""}
                  <CommandAuthorizationBadge group={group}/></small>
              </button>)}
            </nav>;
          })()}

          {selected && !link && <p role="status">正在加载协作记录…</p>}
          {link && <ManageGroupDetail key={opening+":"+link.id+":"+link.status+":"+(link.memberMode??"")}
            topic={current} group={link} roster={snapshot?.windows??[]} presence={presence?.[link.id]}/>}
        </>}
      </>}
    </div>
  </dialog>;
}

function ShareTemplatesSection({topic,roster}:{topic:Topic;roster:WindowView[]}) {
  const [templates,setTemplates]=useState<ShareTemplate[]>([]);
  const [loading,setLoading]=useState(true);
  const [busyId,setBusyId]=useState("");
  const [reissued,setReissued]=useState<{id:string;link:string;expiresAt?:number|null;connection:string}|null>(null);
  const [error,setError]=useState("");

  const refresh=useCallback(async()=>{
    setLoading(true);
    setError("");
    try {
      const headers=pageId ? {"X-FF-View":pageId} : undefined;
      const list=await request<ShareTemplate[]>("/peers/shares?topicId="+encodeURIComponent(topic.id),{headers});
      setTemplates(Array.isArray(list) ? list : []);
    } catch (err) {
      setError((err as Error).message || "无法读取邀请记录");
    } finally {
      setLoading(false);
    }
  },[topic.id]);

  useEffect(()=>{ void refresh(); },[refresh]);

  async function reissue(item:ShareTemplate) {
    setBusyId(item.id);
    setError("");
    try {
      const res=await request<{link:string;id:string;expiresAt?:number|null}>("/peers/shares/"+encodeURIComponent(item.id)+"/reissue",{method:"POST",body:{}});
      const onlyMember=item.selection?.memberMode==="selected" && item.selection.members.length===1 ? item.selection.members[0] : undefined;
      const href=buildShareHref(res.link, topic.name, item.purpose, onlyMember);
      setReissued({id:item.id, link:href, expiresAt:res.expiresAt, connection:item.connection});
      await copyText(href).then(()=>toast("已重新生成并复制协作链接","success"),()=>toast("已重新生成协作链接","success"));
      void refresh();
    } catch (err) {
      setError((err as Error).message || "重发链接失败");
    } finally {
      setBusyId("");
    }
  }

  async function disable(item:ShareTemplate) {
    setBusyId(item.id);
    setError("");
    try {
      await request("/peers/shares/"+encodeURIComponent(item.id),{method:"DELETE"});
      if (reissued?.id===item.id) setReissued(null);
      toast("已停用该分享邀请","success");
      void refresh();
    } catch (err) {
      setError((err as Error).message || "停用邀请失败");
    } finally {
      setBusyId("");
    }
  }

  if (loading && !templates.length) return <p className="group-collab-summary">正在读取邀请记录…</p>;
  if (!templates.length && !error) return null;

  const memberName=(id:string)=>roster.find(v=>v.agent.id===id)?.agent.name ?? id.slice(0,8);

  return <section className="group-collab-share-list" aria-label="分享邀请记录">
    <h3>分享邀请记录 <small>{templates.length}</small></h3>
    {error && <p className="form-error" role="alert">{error}</p>}
    {templates.map(item=>{
      const scope=item.selection?.memberMode==="selected"
        ? "指定成员："+(item.selection.members.map(memberName).join("、") || "未指定")
        : "整个小组（含未来成员）";
      return <div key={item.id} className="ui-artifact group-share-card">
        <div className="group-share-card-head">
          <strong>{item.purpose || "未填写用途"}</strong>
          <small>{item.connection==="rtc" ? "跨内网" : "直连"} · {formatInviteExpiry(item.expiresAt, item.connection)}</small>
        </div>
        <div className="group-share-card-meta">
          <span>{scope}</span>
          <div className="group-share-card-actions">
            <button type="button" className="button compact" disabled={busyId===item.id} onClick={()=>void reissue(item)}>
              {busyId===item.id ? "生成中…" : "重发链接"}
            </button>
            <button type="button" className="text-button danger" disabled={busyId===item.id} onClick={()=>void disable(item)}>停用</button>
          </div>
        </div>
        {reissued?.id===item.id && <div className="group-share-reissued">
          <input readOnly value={reissued.link} onFocus={e=>e.target.select()}/>
          <button type="button" className="button compact" onClick={()=>void copyText(reissued.link).then(()=>toast("已复制链接","success"))}>复制</button>
        </div>}
      </div>;
    })}
  </section>;
}

function OpenAgentShareForm({topic,suggested,roster}:{topic:Topic;suggested?:string;roster:WindowView[]}) {
  const [purpose,setPurpose]=useState("");
  const [members,setMembers]=useState<string[]>(suggested ? [suggested] : []);
  const [memberMode,setMemberMode]=useState(suggested ? "selected" : "all");
  const [policy,setPolicy]=useState<GroupPolicy>(policyDefaults);
  const [commandAuthorized,setCommandAuthorized]=useState(false);
  const [expires,setExpires]=useState("");
  const [confirmWrite,setConfirmWrite]=useState(false);
  const [connection,setConnection]=useState<""|"direct"|"rtc">("");
  const [share,setShare]=useState<Share>();
  const [confirmRestart,setConfirmRestart]=useState(false);
  const [createdInvite,setCreatedInvite]=useState<{link:string;expiresAt?:number|null}|null>(null);
  const [busy,setBusy]=useState(false);
  const [feedback,setFeedback]=useState("");
  const inviteRevision=useRef(0);

  const route="/peers/windows/"+topic.leaderWindowId;
  const eligibleRoster=roster.filter(({agent})=>!agent.dedicatedReadOnly || agent.id===topic.leaderWindowId);
  const leader=roster.find(view=>view.agent.id===topic.leaderWindowId);
  const write=policy.permissionMode==="read_write";

  useEffect(()=>{
    const controller=new AbortController();
    void request<Share>(route,{signal:controller.signal}).then(setShare,err=>{
      if (!controller.signal.aborted) setFeedback((err as Error).message);
    });
    return ()=>controller.abort();
  },[route]);

  function invalidate() {
    inviteRevision.current++;
    setCreatedInvite(null);
    setFeedback("");
  }

  async function submit(event:FormEvent) {
    event.preventDefault();
    if (busy) return;
    setBusy(true);
    setFeedback("");
    const revision=inviteRevision.current;
    const selectedIds=memberMode==="selected"
      ? members.filter(id=>eligibleRoster.some(v=>v.agent.id===id && v.agent.topicId===topic.id))
      : [];
    try {
      if (!purpose.trim()) throw new Error("请填写开放用途。");
      if (!connection) throw new Error("请选择连接方式。");
      if (memberMode==="selected" && !selectedIds.length) throw new Error("请至少选择 1 个要开放的 Agent。");
      const current=await request<Share>(route);
      setShare(current);
      if (current.dedicatedReadOnly && !confirmRestart) throw new Error("请确认退出专用审阅模式。");
      if (!(connection==="rtc" ? current.rtc : current.direct)) throw new Error("所选连接不可用，请检查节点或信令设置。");
      if (!current.enabled || current.dedicatedReadOnly || write && current.permissionMode!=="read_write") {
        setShare(await request<Share>(route,{method:"PUT",body:{
          enabled:true, dedicatedReadOnly:false,
          permissionMode:write ? "read_write" : current.permissionMode,
          confirmWrite:write ? confirmWrite : current.permissionMode==="read_write",
          restartTerminal:current.dedicatedReadOnly && leader?.agent.online ? leader.terminal : null
        }}));
      }
      const selection={
        memberMode, commandAuthorized:memberMode==="all" ? commandAuthorized : false,
        expiresAt:expires ? Math.floor(new Date(expires).getTime()/1000) : null,
        members:selectedIds,
        policy:{...policy, action:"approve", confirmWrite}
      };
      const shared=await request<{link:string;id:string;expiresAt?:number|null}>(route+"/group-share",{
        method:"POST", body:{connection, purpose:purpose.trim(), selection}
      });
      if (inviteRevision.current!==revision) return;
      const href=buildShareHref(shared.link, topic.name, purpose.trim(), memberMode==="selected" && selectedIds.length===1 ? selectedIds[0] : undefined);
      setCreatedInvite({link:href, expiresAt:shared.expiresAt});
      setFeedback(shared.expiresAt ? formatInviteExpiry(shared.expiresAt, connection)+"（过期后可在「协作管理 → 我开放的」一键重发）。" : "直连链接已生成，停用前长期有效。");
    } catch (err) {
      setFeedback((err as Error).message);
    } finally {
      setBusy(false);
    }
  }

  return <form className="group-collab-form" onChangeCapture={invalidate} onSubmit={e=>void submit(e)}>
    <strong>开放「{topic.name}」的 Agent</strong>
    <label>用途说明<input required maxLength={300} placeholder="例如：协助前端审查与接口联调" value={purpose} onChange={e=>setPurpose(e.target.value)}/></label>
    <label>连接方式
      <select required value={connection} onChange={e=>{setConnection(e.target.value as ""|"direct"|"rtc");setFeedback("");}}>
        <option value="" disabled>请选择连接方式</option>
        <option value="direct" disabled={!share?.direct}>直连（邀请链接停用前长期有效）</option>
        <option value="rtc" disabled={!share?.rtc}>跨内网（邀请链接 15 分钟内有效，过期可一键重发）</option>
      </select>
    </label>
    {share && !share.rtc && <small>{shareRtcNote(share.rtcBlockReason)}</small>}
    {share && !share.direct && !share.rtc && <p className="group-collab-summary">请先在工作台设置中配置联邦节点或信令服务器。</p>}
    {share?.dedicatedReadOnly && <label className="group-collab-check">
      <input type="checkbox" required checked={confirmRestart} onChange={e=>setConfirmRestart(e.target.checked)}/>
      退出专用审阅模式{leader?.agent.online ? "并重启组长终端，当前任务将中断" : ""}
    </label>}
    <GroupMembers topic={topic} roster={eligibleRoster} selected={members} mode={memberMode} onMode={setMemberMode} onChange={setMembers}
      label="开放范围" disabled={busy}/>
    {memberMode==="all" && <small className="group-collab-hint">提示：「整个小组」包含本组当前以及未来新增的所有可协作 Agent。</small>}
    <details className="group-collab-policy" open={write||undefined}>
      <summary>权限、配额与合作期限</summary>
      <fieldset>
        <div className="group-collab-quota">
          <label>权限<select value={policy.permissionMode} onChange={e=>{setConfirmWrite(false);setPolicy({...policy,permissionMode:e.target.value});}}>
            <option value="read_only">只读审阅</option><option value="read_write">允许修改</option>
          </select></label>
          <label>次数配额<select value={policy.quotaMode} onChange={e=>setPolicy({...policy,quotaMode:e.target.value})}>
            <option value="daily">每日</option><option value="hourly">每小时</option><option value="total">总次数</option><option value="unlimited">不限次数</option>
          </select></label>
          {policy.quotaMode!=="unlimited" && <label>上限<input type="number" min={1} required value={policy.quotaLimit??""}
            onChange={e=>setPolicy({...policy,quotaLimit:e.target.valueAsNumber||null})}/></label>}
        </div>
        {write && <label className="group-collab-check"><input type="checkbox" required checked={confirmWrite}
          onChange={e=>setConfirmWrite(e.target.checked)}/>确认允许对方提出修改任务</label>}
        <label>合作期限（可选，区别于邀请链接有效期）<input type="datetime-local" value={expires} onChange={e=>setExpires(e.target.value)}/></label>
        <div className="group-collab-checks">
          <label><input type="checkbox" checked={policy.allowUpload} onChange={e=>setPolicy({...policy,allowUpload:e.target.checked})}/>允许附件</label>
        </div>
        {memberMode==="all" && <CommandAuthorizationChoice checked={commandAuthorized} onChange={setCommandAuthorized} disabled={busy}/>}
      </fieldset>
    </details>
    {createdInvite && <label>生成的分享链接<input readOnly value={createdInvite.link} onFocus={e=>e.target.select()}/></label>}
    <div className="group-collab-actions">
      <span role="status">{feedback}</span>
      {createdInvite && <button type="button" className="button" onClick={()=>void copyText(createdInvite.link)
        .then(()=>toast("分享链接已复制","success"),err=>setFeedback(err.message))}>复制链接</button>}
      <button type="submit" className="button primary" disabled={busy || !connection}>生成分享链接</button>
    </div>
  </form>;
}

function JoinExternalForm({topic,initialLink,joined}:{topic:Topic;initialLink:string;joined:(id:string)=>void}) {
  const [link,setLink]=useState(initialLink);
  const [purpose,setPurpose]=useState(()=>parseGroupShare(initialLink)?.purpose ?? "");
  const [busy,setBusy]=useState(false);
  const [feedback,setFeedback]=useState("");
  const preview=parseGroupShare(link);

  async function submit(event:FormEvent) {
    event.preventDefault();
    if (busy) return;
    setBusy(true);
    setFeedback("");
    try {
      if (!preview) throw new Error("请粘贴有效的分享链接（ffcp://…）。");
      const res=await request<{id:string}>("/peers/groups",{
        method:"POST",
        body:{topicId:topic.id, link:preview.url, purpose:purpose.trim() || preview.purpose || "申请协作使用"}
      });
      joined(res.id);
    } catch (err) {
      setFeedback((err as Error).message);
    } finally {
      setBusy(false);
    }
  }

  return <form className="group-collab-form" onSubmit={e=>void submit(e)}>
    <strong>接入外部 Agent 到「{topic.name}」</strong>
    <p className="group-collab-summary">默认单向接入：仅使用对方开放的 Agent，不会反向开放你的本机 Agent。</p>
    <label>分享链接
      <input required value={link} placeholder="粘贴对方发给你的分享链接（ffcp://…）" autoComplete="off" onChange={e=>{
        const value=e.target.value;
        const oldPurpose=parseGroupShare(link)?.purpose ?? "";
        setLink(value);
        if (!purpose || purpose===oldPurpose) setPurpose(parseGroupShare(value)?.purpose ?? "");
      }}/>
    </label>
    {preview && <div className="group-collab-summary">对方 · {preview.name}　连接方式 · {preview.transport}</div>}
    <label>申请说明（选填）<input maxLength={300} placeholder="例如：申请接入协助排查" value={purpose} onChange={e=>setPurpose(e.target.value)}/></label>
    <div className="group-collab-actions">
      <span role="status">{feedback}</span>
      <button type="submit" className="button primary" disabled={busy || !preview}>申请使用</button>
    </div>
  </form>;
}

function ManageGroupDetail({topic,group,roster,presence}:{topic:Topic;group:GroupCollaborationView;roster:WindowView[];presence?:string}) {
  const incoming=!group.requester && group.status==="pending";
  const client=isOneWayClient(group);
  const [preset]=useState(()=>{
    if (!incoming) return null;
    if (group.proposal) return group.proposal;
    const saved=invitationOptions(topic.id);
    return incoming && saved?.purpose!==group.purpose ? null : saved;
  });
  const suggestedId=incoming ? group.suggestedMember : undefined;
  const [members,setMembers]=useState<string[]>(suggestedId ? [suggestedId] : preset?.members ?? group.configuredMembers ?? group.members ?? []);
  const [memberMode,setMemberMode]=useState(client ? "client" : suggestedId ? "selected" : preset ? (preset.memberMode ?? "selected") : incoming ? "all" : (group.memberMode==="all" ? "all" : "selected"));
  const [policy,setPolicy]=useState<GroupPolicy>(preset?.policy ?? group.policy ?? policyDefaults);
  const [commandAuthorized,setCommandAuthorized]=useState(group.policy.commandAuthorized===true);
  const changingCommand=!incoming && !client && commandAuthorized!==(group.policy.commandAuthorized===true);
  const [expires,setExpires]=useState(()=>{
    const time=preset?.expiresAt ?? group.expiresAt;
    if (!time) return "";
    const date=new Date(time*1000);
    return new Date(date.getTime()-date.getTimezoneOffset()*60000).toISOString().slice(0,16);
  });
  const [confirmWrite,setConfirmWrite]=useState(group.policy.permissionMode==="read_write");
  const [restoreLink,setRestoreLink]=useState("");
  const [wantOpen,setWantOpen]=useState(false);
  const [busy,setBusy]=useState(false);
  const [feedback,setFeedback]=useState("");

  const editable=(incoming || !client && group.policy.status==="approved" && available(group) && !canWithdrawGroupApplication(group))
    && topic.status==="active" && !!topic.leaderWindowId;
  const selectedProposal=incoming && group.proposal?.memberMode==="selected" ? group.proposal.members : undefined;
  const eligibleRoster=roster.filter(({agent})=>!agent.dedicatedReadOnly && (!selectedProposal || selectedProposal.includes(agent.id)));
  const canRestore=available(group) && group.requester && (group.needsInvitation || (group.status==="approved" && !group.connected));

  async function restore() {
    const parsed=parseGroupShare(restoreLink);
    if (!parsed) { setFeedback("请粘贴对方重发的有效分享链接。"); return; }
    setBusy(true);
    setFeedback("");
    try {
      await request("/peers/groups/"+group.id+"/restore",{method:"POST",body:{link:parsed.url}});
      setRestoreLink("");
      toast("已发起原位恢复连接","success");
      setFeedback("已提交恢复连接。");
    } catch (err) {
      setFeedback((err as Error).message);
    } finally {
      setBusy(false);
    }
  }

  async function commit(event:FormEvent, decision=incoming ? "approve" : "configure") {
    event.preventDefault();
    if (busy) return;
    setBusy(true);
    setFeedback("");
    try {
      if (decision==="revoke") {
        const withdraw=canWithdrawGroupApplication(group);
        if (await endGroupCollaboration(group)) toast(withdraw ? "已撤回申请。" : client ? "已移除接入。" : "已停止开放。","success");
        return;
      }
      const nextMode=decision==="open" ? (memberMode==="client" ? "selected" : memberMode) : memberMode;
      const selectedMembers=nextMode==="selected"
        ? members.filter(id=>eligibleRoster.some(v=>v.agent.id===id && v.agent.topicId===topic.id))
        : [];
      if ((editable || decision==="open") && !changingCommand && decision!=="reject" && nextMode==="selected" && !selectedMembers.length) {
        throw new Error("请选择要开放的 Agent。");
      }
      await request("/peers/groups/"+group.id,{
        method:"PUT",
        body:{
          memberMode:nextMode,
          commandAuthorized:selectedProposal || nextMode!=="all" ? false : commandAuthorized,
          expiresAt:expires ? Math.floor(new Date(expires).getTime()/1000) : null,
          members:selectedMembers,
          policy:{...policy, action:decision, confirmWrite}
        }
      });
      if (decision==="open") setWantOpen(false);
      setFeedback(incoming ? "已同意使用" : "已保存");
    } catch (err) {
      const msg=(err as Error).message;
      if (decision==="revoke") toast(msg,"error");
      else setFeedback(msg);
    } finally {
      setBusy(false);
    }
  }

  return <form className="group-collab-form" onSubmit={e=>void commit(e)}>
    <strong>{topic.name}{group.remote.name ? " ↔ "+group.remote.name : ""}</strong>
    <div className="group-collab-summary">
      <span>{groupDirectionLabel(group)} · {collaborationDecisionLabel(group)} · {groupConnectionLabel(group, presence)}</span>
      <CommandAuthorizationBadge group={group}/>
      {group.purpose && <p>{group.purpose}</p>}
      {group.remote.members.length>0 && <p>对方成员 · {group.remote.members.map(m=>"@"+m.name).join("、")}</p>}
      {group.remoteQuota?.remaining!=null && <small>对端剩余 {group.remoteQuota.remaining} 次</small>}
    </div>

    {canRestore && <div className="ui-artifact group-restore-box">
      <strong>原位恢复连接</strong>
      <small>如原链接已过期或对端重发了新链接（同节点且证书指纹一致），粘贴即可原地恢复，保留原协作记录；若对端更换了证书指纹，请移除后重新接入。</small>
      <div className="group-share-reissued">
        <input value={restoreLink} placeholder="粘贴对方重发的新链接（ffcp://…）" onChange={e=>setRestoreLink(e.target.value)} autoComplete="off"/>
        <button type="button" className="button compact" disabled={busy || !restoreLink.trim()} onClick={()=>void restore()}>恢复连接</button>
      </div>
    </div>}

    {client && available(group) && !incoming && <div className="ui-artifact group-restore-box">
      <strong>单向接入</strong>
      <small>当前仅使用对方开放的 Agent，未反向开放本组 Agent。</small>
      {!wantOpen ? <div><button type="button" className="text-button" onClick={()=>{setMemberMode("selected");setWantOpen(true);}}>改为双向：显式开放我的 Agent…</button></div> : <>
        <GroupMembers topic={topic} roster={eligibleRoster} selected={members} mode={memberMode} onMode={setMemberMode} onChange={setMembers} label="要开放的本组成员" disabled={busy}/>
        <div className="group-collab-actions">
          <button type="button" className="button compact" onClick={()=>{setMemberMode("client");setWantOpen(false);}}>取消</button>
          <button type="button" className="button primary compact" disabled={busy} onClick={e=>void commit(e,"open")}>确认开放我的 Agent</button>
        </div>
      </>}
    </div>}

    {editable && <>
      {!selectedProposal && memberMode==="all" && <CommandAuthorizationChoice checked={commandAuthorized} onChange={setCommandAuthorized} disabled={busy}/>}
      {changingCommand && <small>保存后生效，原协作配置会保留。</small>}
      <GroupMembers topic={topic} roster={eligibleRoster} selected={members} mode={memberMode} onMode={setMemberMode} onChange={setMembers}
        label="开放范围" disabled={busy||changingCommand||commandAuthorized&&!incoming} selectedOnly={!!selectedProposal}/>
      <details className="group-collab-policy" open={policy.permissionMode==="read_write"||undefined}>
        <summary>权限、配额与合作期限</summary>
        <fieldset disabled={changingCommand}>
          <div className="group-collab-quota">
            <label>权限<select value={policy.permissionMode} onChange={e=>{setConfirmWrite(false);setPolicy({...policy,permissionMode:e.target.value});}}>
              <option value="read_only">只读审阅</option><option value="read_write">允许修改</option>
            </select></label>
            <label>次数配额<select disabled={commandAuthorized&&!incoming} value={policy.quotaMode} onChange={e=>setPolicy({...policy,quotaMode:e.target.value})}>
              <option value="daily">每日</option><option value="hourly">每小时</option><option value="total">总次数</option><option value="unlimited">不限次数</option>
            </select></label>
            {policy.quotaMode!=="unlimited" && <label>上限<input type="number" min={1} required disabled={commandAuthorized&&!incoming} value={policy.quotaLimit??""}
              onChange={e=>setPolicy({...policy,quotaLimit:e.target.valueAsNumber||null})}/></label>}
          </div>
          {policy.permissionMode==="read_write" && <label className="group-collab-check"><input type="checkbox" required checked={confirmWrite}
            onChange={e=>setConfirmWrite(e.target.checked)}/>确认允许对方提出修改任务</label>}
          <label>合作期限（可选）<input type="datetime-local" value={expires} onChange={e=>setExpires(e.target.value)}/></label>
          <div className="group-collab-checks">
            <label><input type="checkbox" disabled={commandAuthorized&&!incoming} checked={policy.allowUpload} onChange={e=>setPolicy({...policy,allowUpload:e.target.checked})}/>允许附件</label>
            {!incoming && <label><input type="checkbox" checked={policy.paused} onChange={e=>setPolicy({...policy,paused:e.target.checked})}/>暂停协作</label>}
          </div>
        </fieldset>
      </details>
    </>}

    <div className="group-collab-actions">
      <span role="status">{feedback}</span>
      {available(group) && topic.status==="active" && <button className="ui-button ui-button--danger" type="button" disabled={busy}
        onClick={e=>void commit(e, incoming ? "reject" : "revoke")}>
        {incoming ? "拒绝" : canWithdrawGroupApplication(group) ? "撤回申请" : client ? "移除接入" : "停止开放"}
      </button>}
      {editable && <button type="submit" className="button primary" disabled={busy}>{incoming ? "同意使用" : "保存"}</button>}
    </div>
  </form>;
}

function CooperationPeople({topic,close}:{topic:string;close:()=>void}) {
  const {snapshot,rosters}=useWorkbench();
  const ids=new Set(rosters.get(topic)?.members.map(view=>view.agent.id));
  const contacts=snapshot?.federation?.contacts?.filter(contact=>ids.has(contact.windowId))??[];
  const remotes=snapshot?.federation?.remotes.filter(remote=>remote.topicId===topic)??[];
  if (!contacts.length && !remotes.length) return <p className="group-collab-summary">暂无旧协作成员。</p>;
  return <div className="group-collab-list" aria-label="旧协作成员">
    {contacts.map(contact=><button key={contact.id} type="button" className="ui-button ui-button--ghost"
      onClick={()=>{close();viewReturnContact(contact.id);}}>@{contact.name}<small>{contact.nodeName}</small></button>)}
    {remotes.map(remote=><button key={remote.id} type="button" className="ui-button ui-button--ghost"
      onClick={()=>{close();openRemoteDetails(remote.id,topic);}}>@{remote.agentName}<small>{remote.nodeName}</small></button>)}
  </div>;
}
