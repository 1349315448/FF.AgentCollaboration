import {useLayoutEffect,useEffect,useRef,useState,type FormEvent} from "react";
import {useWorkbench,type Topic,type WindowView} from "../../store/workbenchStore";
import {request} from "../../services/api";
import {groupSections} from "./collaborationOverview";
import {pageId,pageRetired} from "../../services/workbenchPage";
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

type Entry={id?:string;tab:"local"|"external"|"people";member?:string;entry?:GroupCollaborationEntry};
const tabs=["协作总览","发起协作","本机小组"] as const;
type Props={applicationSent:(topic:string,id:string)=>void};

export function GroupCollaborationDialog(props:Props) {
  const {topic,snapshot}=useWorkbench();
  const dialog=useRef<HTMLDialogElement>(null);
  const [entry,start]=useState<Entry>();
  const [opening,bump]=useState(0);
  const [own,setOwn]=useState("");
  const groups=snapshot?.federation?.groups??[];
  const topics=snapshot?.topics.filter(t=>t.status==="active")??[];
  const current=topics.find(t=>t.id===own);
  useEffect(()=>{
    const open=(event:Event)=>{
      const detail=(event as CustomEvent<Entry>).detail;
      const target=groups.find(g=>g.id===detail.id);
      setOwn(target?.topic??detail.entry?.topicId??topic?.id??topics[0]?.id??"");
      start(detail);
      bump(n=>n+1);
      if (!dialog.current?.open) dialog.current?.showModal();
    };
    window.addEventListener("ff:group-collaboration",open);
    return ()=>window.removeEventListener("ff:group-collaboration",open);
  },[topic?.id,snapshot]);
  const close=()=>dialog.current?.close();
  return <dialog ref={dialog} id="group-collaboration-dialog" className="ui-dialog" aria-labelledby="group-collaboration-title"
    closedby="any" onClose={()=>start(undefined)}>
    {entry && <Collaboration key={[opening,own,current?.leaderWindowId,pageId].join(":")} {...props}
      entry={entry} topic={current} topics={topics} close={close} switchTopic={id=>{setOwn(id);start({tab:"external"});}}/>}
  </dialog>;
}

function Collaboration({entry,topic,topics,close,switchTopic,applicationSent}:Props & {
  entry:Entry;topic?:Topic;topics:Topic[];close:()=>void;switchTopic:(id:string)=>void
}) {
  const {snapshot,rosters}=useWorkbench();
  const fed=snapshot?.federation;
  const roster=snapshot?.windows??[];
  const id=topic?.id??"";
  const initial=entry.entry?.action;
  const [tab,setTab]=useState(entry.tab==="local"?2:initial==="share"||initial==="join"?1:0);
  const [choice,choose]=useState(initial);
  const [opened,setOpened]=useState(initial==="share");
  const [people,showPeople]=useState(entry.tab==="people");
  const [query,search]=useState("");
  const [selected,select]=useState(entry.id);
  const [invalid,reset]=useState(0);
  const [version,refresh]=useState(0);
  const [visited,visit]=useState(tab===0);
  const {review,waiting,current,history}=groupSections(fed?.groups??[],id,query);
  const [past,setPast]=useState(()=>history.some(g=>g.id===entry.id));
  const ownIds=new Set(rosters.get(id)?.members.map(v=>v.agent.id));
  const legacy=fed?.contacts?.some(c=>ownIds.has(c.windowId))||fed?.remotes?.some(r=>r.topicId===id);
  const visible=tab===0&&!past;
  const alive=useCurrentPage();
  const focusId=useRef(entry.id);
  const awaiting=useRef<string|undefined>(undefined);
  // Track only the application opened by this user, never steal focus on unrelated SSE changes.

  const active=selected && [...review,...current,...waiting].find(g=>g.id===selected);
  useEffect(()=>{
    if (!visible || !active) return;
    if (awaiting.current===active.id && active.status==="approved") {
      focusId.current=active.id;
      awaiting.current=undefined;
    }
    if (focusId.current!==active.id) return;
    if (canWithdrawGroupApplication(active)) awaiting.current=active.id;
    document.getElementById("collab-"+active.id)?.scrollIntoView({block:"start"});
    focusId.current=undefined;
  },[visible,active]);
  function navigate(index:number) {
    setTab(index);
    if (!index) visit(true);
  }
  function section(title:string,groups:GroupCollaborationView[]) {
    if (!groups.length || !topic) return null;
    return <section className="collab-section"><h3>{title} <small>{groups.length}</small></h3>
      {groups.map(g=><ManageGroupDetail key={[g.id,g.status,g.memberMode,g.policy.commandAuthorized,g.policy.paused,g.policy.permissionMode,g.policy.quotaMode,g.policy.quotaLimit,g.policy.allowUpload,g.expiresAt,g.configuredMembers?.join(",")].join(":")}
        topic={topic} group={g} roster={roster} presence={fed?.presence?.[g.id]} expanded={selected===g.id}
        toggle={()=>{awaiting.current=undefined;select(selected===g.id?undefined:g.id);}}/>)}
    </section>;
  }
  return <>
    <header className="dialog-header"><h2 id="group-collaboration-title">{past?"历史记录":"协作"}</h2>
      {topic && (past||tab===0) && <button type="button" className="button collab-history" onClick={()=>setPast(!past)}>{past?"← 返回总览":"历史记录"}</button>}
      <button type="button" className="icon-button" aria-label="关闭协作" onClick={close}>×</button>
    </header>
    <div hidden={past} className="collab-navigation">
      <nav className="ui-tabs group-collab-tabs" role="tablist" aria-label="协作功能">
        {tabs.map((label,i)=><button key={label} role="tab" id={"collab-tab-"+i} aria-controls={"collab-panel-"+i}
          aria-selected={tab===i} tabIndex={tab===i?0:-1} onClick={()=>navigate(i)} onKeyDown={e=>{
            const index=({Home:0,End:2,ArrowLeft:(i+2)%3,ArrowRight:(i+1)%3} as Record<string,number>)[e.key];
            if(typeof index!=="number") return;
            e.preventDefault();navigate(index);document.getElementById("collab-tab-"+index)?.focus();
          }}>{label}</button>)}
      </nav>
      <label className="group-collab-own">当前小组<select value={id} onChange={e=>switchTopic(e.target.value)}>
        {!topic&&<option value="">选择进行中的小组</option>}
        {topics.map(t=><option key={t.id} value={t.id} title={t.project}>{t.name}{!t.leaderWindowId&&" · 待设组长"}</option>)}
      </select></label>
    </div>
    {!topic?<p className="group-collab-body">请先选择进行中的小组。</p>:<>
      <div hidden={!visible} role="tabpanel" aria-labelledby="collab-tab-0" id="collab-panel-0" className="group-collab-body">
        <div className="collab-search"><input type="search" aria-label="搜索协作" placeholder="搜索小组、对方成员或用途" value={query} onChange={e=>search(e.target.value)}/>
          {legacy&&<button className="button" aria-expanded={people} onClick={()=>showPeople(!people)}>旧协作成员</button>}</div>
        {people&&<CooperationPeople topic={id} close={close}/>}
        {section("待我审批",review)}
        {section("等对方回复",waiting)}
        {section("当前协作",current)}
        {!review.length&&!waiting.length&&!current.length&&<div className="collab-empty">{query?"没有匹配的协作":"本组暂无协作连接"}
          <button className="button" onClick={()=>query?search(""):navigate(1)}>{query?"清空搜索":"发起协作"}</button></div>}
        {visited&&<ShareTemplatesSection topic={topic} roster={roster} version={version} invalidated={()=>reset(n=>n+1)} query={query}/>}
      </div>
      {past&&<div className="group-collab-body"><strong>{topic.name} · 已结束的协作</strong>
        {history.map(g=><article key={g.id} className="ui-card collab-card"><strong>{g.remote.name||g.user}</strong>
          <span>{collaborationDecisionLabel(g)} · {g.purpose}</span></article>)}
        {!history.length&&<p>本组暂无历史记录。</p>}</div>}
      <div hidden={tab!==1||past} role="tabpanel" aria-labelledby="collab-tab-1" id="collab-panel-1" className="group-collab-body">
        <div className="collab-options">
          <button aria-pressed={choice==="share"} onClick={()=>{choose("share");setOpened(true);}}>开放我的 Agent / 小组<small>生成链接，由我审批接入申请</small></button>
          <button aria-pressed={choice==="join"} onClick={()=>choose("join")}>接入外部 Agent<small>粘贴链接，申请使用对方成员</small></button>
        </div>
        {!topic.leaderWindowId?<p>请先为「{topic.name}」设置组长。</p>:<>
          {opened&&<div hidden={choice!=="share"}><OpenAgentShareForm topic={topic} suggested={entry.entry?.action==="share"?entry.member:undefined}
            roster={roster} created={()=>refresh(n=>n+1)} version={invalid}/></div>}
          <div hidden={choice!=="join"}><JoinExternalForm topic={topic} initialLink={entry.entry?.link??""}
            joined={key=>{
              if(!alive()) return;
              search("");select(key);focusId.current=key;navigate(0);applicationSent(id,key);
              toast("申请已发出，获批后可在原连接向对方开放成员。","success");
            }}/></div>
        </>}
      </div>
      <div hidden={tab!==2||past} role="tabpanel" aria-labelledby="collab-tab-2" id="collab-panel-2" className="group-collab-body">
        <LocalGroupLinks topic={topic} done={()=>{if(alive()) close();}}/>
      </div>
    </>}
  </>;
}

function useCurrentPage(){
  const current=useRef(false);
  const page=pageId;
  useLayoutEffect(()=>{ current.current=true;return ()=>{current.current=false;};},[]);
  return ()=>current.current && page===pageId && !pageRetired;
}

function ShareTemplatesSection({topic,roster,version,query,invalidated}:{topic:Topic;roster:WindowView[];version:number;query:string;invalidated:()=>void}) {
  const [templates,setTemplates]=useState<ShareTemplate[]>([]);
  const [loading,setLoading]=useState(true);
  const [busy,setBusy]=useState("");
  const [reissued,setReissued]=useState<{id:string;link:string}|null>(null);
  const [error,setError]=useState("");
  const [revision,reload]=useState(0);
  const [now,tick]=useState(Date.now);
  const alive=useCurrentPage();
  useEffect(()=>{
    const controller=new AbortController();
    const {signal}=controller;
    setLoading(true);setError("");
    void request<ShareTemplate[]>("/peers/shares?topicId="+encodeURIComponent(topic.id),{headers:{"X-FF-View":pageId},signal})
      .then(list=>{if(!signal.aborted){setTemplates(list);tick(Date.now());}},
        err=>{if(!signal.aborted)setError(err.message||"无法读取邀请记录");})
      .finally(()=>{if(!signal.aborted)setLoading(false);});
    return ()=>controller.abort();
  },[topic.id,version,revision]);
  useEffect(()=>{
    const next=Math.min(...templates.map(t=>(t.expiresAt??Infinity)*1000).filter(time=>time>now));
    if (!Number.isFinite(next)) return;
    const timer=setTimeout(()=>tick(Date.now()),Math.min(2147483647,Math.max(0,next-Date.now())));
    return ()=>clearTimeout(timer);
  },[now,templates]);

  async function manage(item:ShareTemplate,disable:boolean) {
    if(busy) return;
    setBusy(item.id);
    setError("");
    try {
      const path="/peers/shares/"+encodeURIComponent(item.id);
      const res=disable?await request<null>(path,{method:"DELETE"}):
        await request<{link:string;id:string}>(path+"/reissue",{method:"POST",body:{}});
      if(!alive()) return;
      invalidated();
      if(res) {
        const member=item.selection?.memberMode==="selected" && item.selection.members.length===1 ? item.selection.members[0] : undefined;
        setReissued({id:res.id,link:buildShareHref(res.link,topic.name,item.purpose,member)});
        toast("新链接已生成，请复制后发给对方。","success");
      } else {
        if(reissued?.id===item.id) setReissued(null);
        toast("链接已停用，已有连接不受影响。","success");
      }
      reload(n=>n+1);
    } catch(err) {setError((err as Error).message);}
    finally {setBusy("");}
  }

  const items=templates.filter(t=>t.topicId===topic.id && t.purpose.toLowerCase().includes(query.trim().toLowerCase()));
  const expired=(item:ShareTemplate)=>item.expiresAt!=null && item.expiresAt*1000<=now;
  const past=items.filter(expired),valid=items.filter(t=>!expired(t));
  function card(item:ShareTemplate) {
    const scope=item.selection?.memberMode==="selected"
      ? item.selection.members.map(id=>roster.find(v=>v.agent.id===id)?.agent.name??id.slice(0,8)).join("、")
      : "整个小组（含未来成员）";
    return <div key={item.id} className="ui-card collab-card">
      <div className="group-share-card-head"><strong>{item.purpose}</strong>
        <span>{item.connection==="rtc"?"跨内网":"直连"} · {formatInviteExpiry(item.expiresAt,item.connection)}</span></div>
      <div className="group-share-card-meta"><span>{scope}</span>
        <div className="group-share-card-actions">
          <button className="button" disabled={!!busy||loading} onClick={()=>void manage(item,false)}>{busy===item.id?"处理中…":"重发链接"}</button>
          <button className="button danger" disabled={!!busy||loading} onClick={()=>void manage(item,true)}>停用链接</button>
        </div>
      </div>
      {!expired(item)&&reissued?.id===item.id&&<div className="group-share-reissued">
        <input readOnly value={reissued.link} onFocus={e=>e.target.select()}/>
        <button className="button" onClick={()=>void copyText(reissued.link).then(()=>toast("已复制链接","success"),()=>setError("请手动复制链接"))}>复制</button>
      </div>}
    </div>;
  }
  if(!items.length&&!error&&!loading)return null;
  return <section className="collab-section" aria-label="分享邀请记录">
    {loading&&<span role="status">正在读取邀请记录…</span>}
    {error&&<div role="alert">{error} <button className="button" onClick={()=>reload(n=>n+1)}>重试</button></div>}
    {!!valid.length&&<><h3>可用邀请 <small>{valid.length}</small></h3>{valid.map(card)}</>}
    {!!past.length&&<details><summary>已过期邀请（{past.length}） · 可重发</summary>{past.map(card)}</details>}
    {!!items.length&&<small>重发会替换原链接。停用链接不影响已有连接。</small>}
  </section>;
}

function OpenAgentShareForm({topic,suggested,roster,created,version}:{created:()=>void;version:number;topic:Topic;suggested?:string;roster:WindowView[]}) {
  const [purpose,setPurpose]=useState("");
  const [members,setMembers]=useState<string[]>(suggested ? [suggested] : []);
  const [memberMode,setMemberMode]=useState(suggested ? "selected" : "all");
  const [policy,setPolicy]=useState<GroupPolicy>(policyDefaults);

  const [expires,setExpires]=useState("");
  const [confirmWrite,setConfirmWrite]=useState(false);
  const [connection,setConnection]=useState<""|"direct"|"rtc">("");
  const [share,setShare]=useState<Share>();
  const [confirmRestart,setConfirmRestart]=useState(false);
  const [createdInvite,setCreatedInvite]=useState<{link:string;expiresAt?:number|null}|null>(null);
  const [busy,setBusy]=useState(false);
  const [feedback,setFeedback]=useState("");
  const inviteRevision=useRef(0);
  const [attempt,retry]=useState(0);
  const alive=useCurrentPage();
  useEffect(()=>{invalidate();},[version]);

  const route="/peers/windows/"+topic.leaderWindowId;
  const eligibleRoster=roster.filter(({agent})=>!agent.dedicatedReadOnly || agent.id===topic.leaderWindowId);
  const leader=roster.find(view=>view.agent.id===topic.leaderWindowId);
  const write=policy.permissionMode==="read_write";

  useEffect(()=>{
    setFeedback("");
    const controller=new AbortController();
    void request<Share>(route,{signal:controller.signal}).then(setShare,err=>{
      if (!controller.signal.aborted) setFeedback((err as Error).message);
    });
    return ()=>controller.abort();
  },[route,attempt]);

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
      if(!alive()||revision!==inviteRevision.current)return;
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
      if(!alive()||revision!==inviteRevision.current)return;
      const selection={
        memberMode, commandAuthorized:false,
        expiresAt:expires ? Math.floor(new Date(expires).getTime()/1000) : null,
        members:selectedIds,
        policy:{...policy, action:"approve", confirmWrite}
      };
      const shared=await request<{link:string;id:string;expiresAt?:number|null}>(route+"/group-share",{
        method:"POST", body:{connection, purpose:purpose.trim(), selection}
      });
      if (!alive()) return;
      created();
      if (inviteRevision.current!==revision) return;
      const href=buildShareHref(shared.link, topic.name, purpose.trim(), memberMode==="selected" && selectedIds.length===1 ? selectedIds[0] : undefined);
      setCreatedInvite({link:href, expiresAt:shared.expiresAt});
      setFeedback(shared.expiresAt ? formatInviteExpiry(shared.expiresAt, connection)+"（过期后可在「协作总览」一键重发）。" : "直连链接已生成，停用前长期有效。");
    } catch (err) {
      setFeedback((err as Error).message);
    } finally {
      setBusy(false);
    }
  }

  if(!share)return <div role="status">{feedback||"正在检查连接方式…"}{feedback&&<button className="button" onClick={()=>retry(n=>n+1)}>重试</button>}</div>;
  return <form className="group-collab-form" onChangeCapture={invalidate} onSubmit={e=>void submit(e)}>
    <fieldset className="collab-inputs" disabled={busy}>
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
    <PolicyFields {...{policy,setPolicy,expires,setExpires,confirmWrite,setConfirmWrite}} disabled={busy}/>
    </fieldset>
    {createdInvite && <label>生成的分享链接<input readOnly value={createdInvite.link} onFocus={e=>e.target.select()}/></label>}
    <div className="group-collab-actions">
      <span role="status">{feedback}</span>
      {createdInvite && <button type="button" className="button" onClick={()=>void copyText(createdInvite.link)
        .then(()=>toast("分享链接已复制","success"),err=>setFeedback(err.message))}>复制链接</button>}
      <button type="submit" className="button primary" disabled={busy || !connection}>{busy?"生成中…":"生成分享链接"}</button>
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
      <input required disabled={busy} value={link} placeholder="粘贴对方发给你的分享链接（ffcp://…）" autoComplete="off" onChange={e=>{
        const value=e.target.value;
        const oldPurpose=parseGroupShare(link)?.purpose ?? "";
        setLink(value);
        if (!purpose || purpose===oldPurpose) setPurpose(parseGroupShare(value)?.purpose ?? "");
      }}/>
    </label>
    {preview && <div className="group-collab-summary">对方 · {preview.name}　连接方式 · {preview.transport}</div>}
    <label>申请说明（选填）<input disabled={busy} maxLength={300} placeholder="例如：申请接入协助排查" value={purpose} onChange={e=>setPurpose(e.target.value)}/></label>
    <div className="group-collab-actions">
      <span role="status">{feedback}</span>
      <button type="submit" className="button primary" disabled={busy || !preview}>{busy?"提交中…":"申请使用"}</button>
    </div>
  </form>;
}

function PolicyFields({policy,setPolicy,expires,setExpires,confirmWrite,setConfirmWrite,disabled}:{
  policy:GroupPolicy;setPolicy:(policy:GroupPolicy)=>void;expires:string;setExpires:(value:string)=>void;
  confirmWrite:boolean;setConfirmWrite:(value:boolean)=>void;disabled:boolean
}) {
  const write=policy.permissionMode==="read_write";
  return <fieldset disabled={disabled}><legend>权限、配额与合作期限</legend>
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
  </fieldset>;
}

function ManageGroupDetail({topic,group,roster,presence,expanded,toggle}:{
  topic:Topic;group:GroupCollaborationView;roster:WindowView[];presence?:string;expanded:boolean;toggle:()=>void
}) {
  const incoming=!group.requester && group.status==="pending";
  const waiting=canWithdrawGroupApplication(group);
  const client=isOneWayClient(group);
  const provider=isOneWayProvider(group);
  const canRestore=group.requester && (group.needsInvitation || (!group.connected && !waiting));
  const canOpen=client && group.status==="approved" && !!topic.leaderWindowId;
  const editable=(incoming || !client && group.policy.status==="approved" && !waiting) && !!topic.leaderWindowId;
  const [busy,setBusy]=useState(false);
  const [feedback,setFeedback]=useState("");
  const [showRestore,setShowRestore]=useState(false);
  const [restoreLink,setRestoreLink]=useState("");
  const [all,setAll]=useState(group.memberMode==="all");
  const [command,setCommand]=useState(group.policy.commandAuthorized===true);
  const alive=useCurrentPage();
  const agentNames=(ids:string[])=>ids.map(id=>roster.find(v=>v.agent.id===id)?.agent.name??id.slice(0,8)).join("、");
  const own=client?"未开放":group.policy.commandAuthorized?"全组 · 指挥授权":group.memberMode==="all"?"整个小组":agentNames(group.configuredMembers??group.members)||"暂无成员";
  const other=provider?"对方未开放":group.remote.members.map(m=>m.name).join("、")||"暂无成员";
  const route="/peers/groups/"+group.id;
  async function act(operation:()=>Promise<unknown>,message:string) {
    if(busy)return;
    setBusy(true);setFeedback("");
    try {
      if(await operation()===false || !alive()) return;
      setFeedback(message);toast(message,"success");
    }catch(err){setFeedback((err as Error).message);}
    finally{setBusy(false);}
  }
  function configure(paused:boolean,commandAuthorized:boolean) {
    return request(route,{method:"PUT",body:{
      memberMode:group.memberMode,members:group.configuredMembers??group.members,expiresAt:group.expiresAt,
      commandAuthorized,policy:{...group.policy,action:"configure",paused,confirmWrite:group.policy.permissionMode==="read_write"}
    }});
  }
  const paused=group.policy.paused;
  const showEditor=editable||canOpen;
  return <article className="ui-card collab-card" id={"collab-"+group.id}>
    <div className="group-share-card-head">
      <strong>{group.remote.name||group.user||"外部小组"}</strong>
      <span>{incoming||waiting?collaborationDecisionLabel(group):groupDirectionLabel(group)+" · "+groupConnectionLabel(group,presence)}</span>
    </div>
    {group.purpose&&<div>{group.purpose}</div>}
    {!waiting&&!incoming&&<div className="group-collab-summary">
      <div><b>我可用</b> {other}{!provider&&group.remoteQuota?.remaining!=null?"（剩余 "+group.remoteQuota.remaining+" 次）":""}</div>
      <div><b>我开放</b> {own}<CommandAuthorizationBadge group={group}/></div>
    </div>}
    {canRestore&&!group.needsInvitation&&<div><button className="button" aria-expanded={showRestore} onClick={()=>setShowRestore(!showRestore)}>
      {showRestore?"收起恢复表单":"使用新链接恢复"}</button></div>}
    {canRestore&&(group.needsInvitation||showRestore)&&<div className="group-restore-box">
      <span>如需恢复，请使用对方同一节点、同一证书的新链接。</span>
      <div className="group-share-reissued">
        <input value={restoreLink} placeholder="粘贴对方重发的链接" onChange={e=>setRestoreLink(e.target.value)} autoComplete="off"/>
        <button className="button" disabled={busy||!restoreLink.trim()} onClick={()=>{
          const parsed=parseGroupShare(restoreLink);
          if(!parsed){setFeedback("请粘贴有效分享链接。");return;}
          void act(async()=>{await request(route+"/restore",{method:"POST",body:{link:parsed.url}});setRestoreLink("");},"已提交恢复连接");
        }}>恢复连接</button>
      </div>
    </div>}
    <div className="collab-controls">
      {showEditor&&<button className={expanded?"button":"button primary"} aria-expanded={expanded} disabled={busy} onClick={toggle}>
        {expanded?"收起设置":incoming?"审批申请":client?"向对方开放":"修改权限"}</button>}
      {!waiting&&!incoming&&group.policy.status==="approved"&& (client||!!topic.leaderWindowId)&&
        <button className="button" disabled={busy} onClick={()=>void act(()=>configure(!paused,!!group.policy.commandAuthorized),paused?"已取消本方暂停":"已暂停协作")}>
          {paused?"恢复协作":"暂停协作"}</button>}
      <button className="button danger" disabled={busy} onClick={()=>void act(
        ()=>incoming?request(route,{method:"PUT",body:{members:[],memberMode:group.memberMode,policy:{...group.policy,action:"reject"}}}):endGroupCollaboration(group),
        incoming?"已拒绝":waiting?"已撤回申请":"已解除连接")}>{incoming?"拒绝":waiting?"撤回申请":"解除连接"}</button>
    </div>
    {showEditor&&expanded&&<div>
      <AccessEditor topic={topic} group={group} roster={roster} busy={busy} scopeChanged={mode=>{setAll(mode==="all");setCommand(!!group.policy.commandAuthorized);}} save={body=>act(()=>request(route,{method:"PUT",body}),incoming?"已同意使用":client?"已向对方开放":"已保存")}/>
      {editable&&!incoming&&(all||group.policy.commandAuthorized)&&<div className="collab-command">
        <CommandAuthorizationChoice checked={command} onChange={setCommand} disabled={busy}/>
        <button className="button" disabled={busy||command===!!group.policy.commandAuthorized}
          onClick={()=>void act(()=>configure(paused,command),"已保存指挥授权")}>保存指挥授权</button>
      </div>}
    </div>}
    {(busy||feedback)&&<span role="status">{busy?"正在提交…":feedback}</span>}
  </article>;
}

function AccessEditor({topic,group,roster,busy,save,scopeChanged}:{scopeChanged:(mode:string)=>void;topic:Topic;group:GroupCollaborationView;roster:WindowView[];busy:boolean;save:(body:unknown)=>Promise<void>}) {
  const incoming=group.status==="pending";
  const client=isOneWayClient(group);
  const preset=incoming?group.proposal:null;
  const restricted=preset?.memberMode==="selected"?preset.members:undefined;
  const eligible=roster.filter(({agent})=>agent.topicId===topic.id&&!agent.dedicatedReadOnly&&(!restricted||restricted.includes(agent.id)));
  const [members,setMembers]=useState<string[]>(client?[]:preset?.members??(incoming&&group.suggestedMember?[group.suggestedMember]:group.configuredMembers??group.members));
  const [memberMode,setMemberMode]=useState(client||restricted||incoming&&group.suggestedMember?"selected":(preset?.memberMode??group.memberMode)==="all"?"all":"selected");
  const [policy,setPolicy]=useState<GroupPolicy>(client?policyDefaults:preset?.policy??group.policy);
  const [confirmWrite,setConfirmWrite]=useState(false);
  const [expires,setExpires]=useState(()=>{
    const time=client?null:preset?.expiresAt??group.expiresAt;
    if(!time)return "";
    const date=new Date(time*1000);
    return new Date(date.getTime()-date.getTimezoneOffset()*60000).toISOString().slice(0,16);
  });
  const selected=eligible.filter(v=>members.includes(v.agent.id));
  const all=memberMode==="all";
  const locked=!incoming&&!client&&!!group.policy.commandAuthorized;
  const write=policy.permissionMode==="read_write";
  const quota=({daily:"每日",hourly:"每小时",total:"共"} as Record<string,string>)[policy.quotaMode];
  function submit(e:FormEvent) {
    e.preventDefault();
    if(busy||locked||write&&!confirmWrite||!all&&!selected.length)return;
    void save({memberMode,members:all?[]:selected.map(v=>v.agent.id),commandAuthorized:false,
      expiresAt:expires?Math.floor(new Date(expires).getTime()/1000):null,
      policy:{...policy,action:incoming?"approve":client?"open":"configure",confirmWrite}});
  }
  return <form className="group-collab-form" onSubmit={submit}>
    {locked&&<p>如要修改原权限，请先关闭并保存指挥授权。</p>}
    <GroupMembers topic={topic} roster={eligible} selected={members} mode={memberMode} onMode={mode=>{scopeChanged(mode);setMemberMode(mode);}} onChange={setMembers}
      label="开放范围" disabled={busy||locked} selectedOnly={!!restricted}/>
    <PolicyFields {...{policy,setPolicy,confirmWrite,setConfirmWrite,expires,setExpires}} disabled={busy||locked}/>
    <div className="collab-preview">向对方开放 · {all?"整个小组（含未来成员）":selected.map(v=>v.agent.name).join("、")||"请选择成员"}
      {" · "+(write?"允许修改":"只读审阅")+" · "+(quota?quota+(policy.quotaLimit??"—")+" 次":"不限次数")+" · "+(policy.allowUpload?"允许附件":"禁止附件")+" · "+(expires?expires.replace("T"," ")+" 到期":"长期有效")}</div>
    <div className="group-collab-actions"><button type="submit" className="button primary" disabled={busy||locked||!all&&!selected.length||write&&!confirmWrite}>
      {incoming?"同意使用":client?"确认向对方开放":"保存权限"}</button></div>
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
