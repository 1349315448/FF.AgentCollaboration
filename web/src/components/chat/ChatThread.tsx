import { openInspectorView } from "../../store/layoutActivity";
import { composeChat } from "../../services/chatCommands";
import {attachmentRoute} from "../../services/chatAttachment";
import {toast} from "../../services/feedback";
import {ApiImage, ApiDownload} from "../PortalMedia";
import { memo, useMemo, useState } from "react";
import { ChatWindow, findMessage } from "./ChatWindow";
import { isOpenQuestion } from "./chatModel";
import { activityLabels, chatReads, navigation } from "../../services/navigation";
import { copyText } from "../../services/clipboard";
import { WorkspaceIcon } from "../layout/WorkspaceIcon";
import { openRemoteDetails,viewApplication } from "../federation/Federation";
import { CommandAuthorizationBadge, CommandAuthorizationChoice } from "../federation/CommandAuthorization";
import { request } from "../../services/api";
import { remoteWorkbench } from "../../services/workbenchPage";
import { canWithdrawGroupApplication,collaborationDecisionLabel,endGroupCollaboration,groupConnectionLabel,
  openGroupCollaboration,type GroupCollaborationView } from "../../services/permanentGroups";
import { canCancelPost, canDispatchPost, deliveryLabel, isAllCancelled, isReplyToUser, shortMessageId, splitFollowupPrefix, workLabels, type Attachment, type ChatCancelResponse, type ChatPost, type ChatPresence, type ChatTarget, type UpdateAuthorization } from "./chatModel";
import { findChatTextMarks } from "./ChatMarkedText";
import { ChatRichText } from "../common/DataReport";
import { traceOwners } from "./chatOverview";
import { ChatReceiptTraces } from "./ChatReceiptTrace";
import { ConfirmationBatch } from "./ConfirmationBatch";
import { useConfirmationBatches } from "./useConfirmationBatches";
import { UserConfirmationCard } from "./UserConfirmationCard";

const raster = /\.(png|jpe?g|gif|webp|bmp|avif)$/i;
function time(value:string) {
  const date=new Date(value);
  if(!Number.isFinite(date.getTime()))return "";
  const pad=(n:number)=>String(n).padStart(2,"0");
  return `${date.getFullYear()}-${pad(date.getMonth()+1)}-${pad(date.getDate())} ${pad(date.getHours())}:${pad(date.getMinutes())}`;
}

function addressLabel(name:string) {
  if (name==="工作台用户" || name==="我") return "我";
  return name.startsWith("@") ? name : "@"+name;
}

function Receipts({post,presence}:{post:ChatPost;presence:Map<string,ChatPresence>}) {
  const [open,setOpen]=useState(false);
  const received=post.receipts.filter(r=>r.delivery==="delivered"&&!r.acknowledged).length;
  if (!post.receipts.length) return null;
  const activityOf=(receipt:{target:string})=>presence.get(receipt.target)?.activity;
  const activeWork = ["working","replying","need_info","completed","replied"].flatMap(state=>{
    const count=post.receipts.filter(r=>r.work===state).length;
    return count ? [{label:workLabels[state],count}] : [];
  });
  const counts=new Map<string,number>();
  for (const receipt of post.receipts) {
    const label=deliveryLabel(receipt,activityOf(receipt));
    counts.set(label,(counts.get(label)??0)+1);
  }
  const summary=Array.from(counts,([label,count])=>post.receipts.length===1?label:label+" "+count+"/"+post.receipts.length).join(" · ");
  return <div className="chat-receipts">
    <button className="text-button chat-receipt-toggle" type="button" aria-expanded={open} onClick={()=>setOpen(v=>!v)}>
      <span className="chat-receipt-count" key={received} aria-live="polite" data-received={received>0}>{received>0?"✓ ":""}{summary}</span>
      {activeWork.map(({label,count})=><span key={label}> · {label}{post.receipts.length>1?" "+count+"/"+post.receipts.length:""}</span>)}
      <span aria-hidden="true">{open?" ▴":" ▾"}</span>
    </button>
    {open && <ul className="ui-artifact">{post.receipts.map(receipt=><li key={receipt.id}><strong>{receipt.name}</strong>
      <span data-delivered={receipt.delivery==="delivered"&&!receipt.acknowledged}>
        {deliveryLabel(receipt,activityOf(receipt))}
        {receipt.work && workLabels[receipt.work]?" · "+workLabels[receipt.work]:""}
      </span></li>)}</ul>}
  </div>;
}

function ApplicationActions({id,status,group,presence,notice}:{id:string;status?:string;group?:GroupCollaborationView;presence?:string;notice:(message:string)=>void}) {
  const [sending,setSending]=useState(false);
  const [decision,setDecision]=useState("");
  const [commandAuthorized,setCommandAuthorized]=useState(false);
  const current=status==="pending"&&decision?decision:status;
  const details=()=>openGroupCollaboration(id);
  if (group?.requester) {
    const withdraw=canWithdrawGroupApplication(group);
    async function cancel() {
      if (!group||sending) return;
      setSending(true);
      try { await endGroupCollaboration(group); }
      catch(error) {notice((error as Error).message);}
      finally {setSending(false);}
    }
    return <div className="ui-artifact chat-application-card chat-application-actions">
      <span role="status">{collaborationDecisionLabel(group)}
        {group.status==="paused"?" · 已暂停":group.status==="approved"?" · "+groupConnectionLabel(group,presence):""}</span>
      <CommandAuthorizationBadge group={group}/>
      <button type="button" className="text-button" onClick={details}>{withdraw?"查看详情":"查看协作"}</button>
      {withdraw&&<button type="button" className="text-button danger" disabled={sending} onClick={()=>void cancel()}>撤回申请</button>}
    </div>;
  }
  if (current!=="pending") {
    const label:Record<string,string>={approved:"已同意",rejected:"已拒绝",revoked:"已解除",paused:"已同意 · 合作暂停"};
    return <div className="ui-artifact chat-application-card chat-application-actions">
      <span role="status">{label[current??""]??"正在同步申请…"}</span>
      {group&&<CommandAuthorizationBadge group={group}/>}
      {group&&<button type="button" className="text-button" onClick={details}>查看协作</button>}
    </div>;
  }
  const draft=group?.proposal;
  const policy=draft?.policy??group?.policy;
  const quick=group?.memberMode==="all"&&policy?.permissionMode!=="read_write";
  async function decide(action:"approve"|"reject") {
    if (sending) return;
    setSending(true);
    try {
      await request(group?"/peers/groups/"+id:"/peers/grants/"+id,
        {method:"PUT",body:group?{memberMode:"all",members:[],expiresAt:draft?.expiresAt,commandAuthorized,policy:{...policy,action}}:{action}});
      setDecision(action==="approve"?"approved":"rejected");
    } catch(error) {notice((error as Error).message);}
    finally {setSending(false);}
  }
  return <div className="ui-artifact chat-application-card chat-application-actions">
    {group&&<small>{group.memberMode==="all"?"整个小组":"审核时确认成员"} · {policy?.permissionMode==="read_write"?"允许修改":"只读审阅"}
      {policy?.quotaLimit!=null?" · 配额 "+policy.quotaLimit+" 次":""}</small>}
    {quick&&<CommandAuthorizationChoice checked={commandAuthorized} disabled={sending} onChange={setCommandAuthorized}/>}
    <button className="button compact" type="button" disabled={sending} onClick={()=>{
      if (!group) viewApplication(id);
      else if (quick) void decide("approve");
      else details();
    }}>同意使用</button>
    <button className="text-button" type="button" disabled={sending} onClick={()=>void decide("reject")}>拒绝</button>
    {group&&<button className="text-button" type="button" onClick={details}>查看详情</button>}
  </div>;
}

function AgentApplication({topic,id,status}:{topic:string;id:string;status?:string}) {
  return <div className="ui-artifact chat-application-card chat-application-actions">
    <span role="status">{collaborationDecisionLabel({requester:true,status:status??"revoked"})}</span>
    {status&&<button type="button" className="text-button" onClick={()=>openRemoteDetails(id,topic)}>查看协作</button>}
  </div>;
}

function UpdateApproval({approval,notice}:{approval:UpdateAuthorization;notice:(message:string)=>void}) {
  const [busy,setBusy]=useState(false);
  async function decide(decision:string) {
    setBusy(true);
    try {await request("/updates/authorizations/"+approval.id,{method:"POST",body:{decision}});}
    catch (error) {notice((error as Error).message);}
    finally {setBusy(false);}
  }
  const statuses:Record<string,string>={scheduling:"安排中",scheduled:"已安排",applied:"已完成",failed:"执行失败",
    cancelled:"已取消",rejected:"已拒绝",interrupted:"需核对执行状态"};
  return <div className="ui-artifact chat-application-card">
    <strong>{approval.name} 申请{approval.action==="restart"?"重启本机工作台":"将本机工作台更新到 "+approval.version}</strong>
    <small>{approval.mode==="idle"?"等空闲后执行":"立即执行"}</small>
    {approval.status==="pending"?<div className="chat-application-actions">
      <button type="button" className="button compact" disabled={busy} onClick={()=>void decide("once")}>允许本次</button>
      <button type="button" className="text-button" disabled={busy} onClick={()=>void decide("remember")}>以后允许同范围操作</button>
      <button type="button" className="text-button" disabled={busy} onClick={()=>void decide("reject")}>拒绝</button>
    </div>:<div className="chat-application-actions">
      <span role="status">{statuses[approval.status]??approval.status}</span>
      {approval.remembered&&<button type="button" className="text-button" disabled={busy} onClick={()=>void decide("revoke")}>撤销后续授权</button>}
    </div>}
  </div>;
}

function Thread({topic,follow,receipt, visible, posts, busy, loadOlder, hasOlder, canReply, applications,agentApplications,groupApplications,groupPresence, members, presence, targets, onScroll, listRef, notice}:{
  topic:string; follow:React.RefObject<boolean>; receipt?:string; visible:boolean; posts:ChatPost[]; busy:boolean; loadOlder:()=>void; hasOlder:boolean; canReply:boolean;
  applications:Map<string,string>; agentApplications:Map<string,string>; groupApplications:Map<string,GroupCollaborationView>; members:Set<string>;
  groupPresence?:Record<string,string>;
  presence:Map<string,ChatPresence>;
  targets:ChatTarget[];
  onScroll:()=>void; listRef:React.RefObject<HTMLDivElement|null>; notice:(message:string)=>void;
}) {
  const [expanded,setExpanded]=useState(()=>new Set<string>());
  const [cancellingIds,setCancellingIds]=useState<Set<string>>(()=>new Set());
  const batch=useConfirmationBatches(topic,posts,visible,notice);
  const rows=useMemo(()=>batch.current.filter(p=>{
    const card=p.confirmation;
    const group=card&&batch.groups.get(card.id);
    return !group || group[0].id===card?.id;
  }),[batch.current,batch.groups]);
  const owners=useMemo(()=>traceOwners(posts),[posts]);
  const pendingByWindow=new Map<string,string[]>();
  for (const p of batch.current) {
    const card=p.confirmation;
    if(card?.status==="pending" && card.requester) {
      const ids=pendingByWindow.get(card.requester)??[];
      ids.push(batch.groups.get(card.id)?.[0]?.id??p.id);
      pendingByWindow.set(card.requester,ids);
    }
  }
  const quoted=useMemo(()=>{
    const byId=new Map(posts.map(post=>[post.id,post]));
    for(const post of posts) for(const receipt of post.receipts) byId.set(receipt.id,post);
    return byId;
  },[posts]);
  const names=new Map<string,string>();
  for (const target of targets) if (!names.has(target.key)) names.set(target.key,target.name);
  const sendable=new Map(targets.filter(target=>target.kind==="agent"&&!target.referenceOnly).map(target=>[target.key,target.name]));
  const references=targets.map(target=>"#"+target.name.slice(1));
  function locate(post:ChatPost,file:Attachment) {
    openInspectorView({kind:"attachments",selection:{
      selected:file.key,files:post.attachments.map(f=>({name:f.name,key:f.key,route:attachmentRoute(topic,post.id,f.key),project:f.project,path:f.path}))
    }});
  }
  async function withdrawPost(post:ChatPost) {
    if (cancellingIds.has(post.id)) return;
    setCancellingIds(prev=>new Set(prev).add(post.id));
    try {
      const res=await request<ChatCancelResponse>(`/topics/${encodeURIComponent(post.topic)}/chat/${encodeURIComponent(post.id)}/cancel`,{method:"POST",body:{}});
      if (res.skipped?.length>0 && res.cancelledCount>0) {
        notice(`已撤回 ${res.cancelledCount} 位收件人，${res.skipped.length} 位已接收无法撤回`);
      } else if (res.cancelledCount>0) {
        notice("已撤回消息");
      } else {
        notice("消息已全部撤回");
      }
      const allCancelled=res.receipts?.length>0 && res.receipts.every(r=>r.delivery==="cancelled");
      if (allCancelled) {
        const now=Date.now();
        const attachments=post.attachments.map(f=>({
          key:f.key,
          name:f.name,
          expired:f.expiresAt!=null && f.expiresAt*1000<=now
        }));
        composeChat(topic,{kind:"reedit",postId:post.id,
          text:splitFollowupPrefix(post.text).body,
          recipientKeys:post.receipts.map(r=>r.target),
          attachments});
      }
      void chatReads.get(topic)?.refresh(true);
    } catch (error) {
      notice((error as Error).message || "对方已接收，无法撤回");
      void chatReads.get(topic)?.refresh(true);
    } finally {
      setCancellingIds(prev=>{ const next=new Set(prev); next.delete(post.id); return next; });
    }
  }
  return <ChatWindow follow={follow} list={listRef} rows={rows} groups={batch.groups} anchors={batch.props.anchors} visible={visible} receipt={receipt}
    onScroll={onScroll} busy={busy} header={<>
    {hasOlder&&<button className="chat-history text-button" type="button" onClick={loadOlder} disabled={busy}>查看更早消息</button>}
    {!posts.length&&busy&&<div className="chat-sync-empty" role="status" aria-live="polite"><span className="chat-sync-spinner" aria-hidden="true"/>正在同步群消息…</div>}
    {!posts.length&&!busy&&<p className="chat-empty">可以发消息，也可以 @ 组员分派任务。</p>}
    {batch.drawer}
    </>}>
    {post=>{
      const groupCards=post.confirmation && batch.groups.get(post.confirmation.id);
      const mine=post.source==="workbench-user" && post.kind!=="human-in" || post.source==="peer-mailbox"&&post.kind==="outgoing";
      const system=!!post.application || post.source==="workbench-system" || ["audit","blocked","permission"].includes(post.kind??"");
      const canAddress=canReply && !mine && !system && sendable.get(post.source);
      const question=isOpenQuestion(post.confirmation);
      const quickReply=!question && canAddress;
      const followupKeys=canReply && mine && !system && !post.confirmation
        ? [...new Set(post.receipts.map(r=>r.target).filter(key=>sendable.has(key)))]
        : [];
      const followupSummary=post.text.replace(/\s+/g," ").trim().slice(0,48)+(post.text.replace(/\s+/g," ").trim().length>48?"…":"");
      const group=post.kind==="group-application"&&post.application?groupApplications.get(post.application):undefined;
      const reply=post.replyTo && quoted.get(post.replyTo);
      const sender=post.kind==="human-in" ? undefined : presence.get(post.source);
      const status=sender&&(sender.label??activityLabels[sender.activity]);
      const senderName=system || post.source==="workbench-restart" || post.source==="workbench-interrupt-retry" ? post.sender : addressLabel(post.sender);
      const recipients=post.recipients??post.receipts.map(r=>post.kind==="incoming" ? names.get(r.target)??r.name : r.name);
      let destination=recipients.map(addressLabel).join("、");
      if (!destination && !system) {
        if (reply) destination=addressLabel(reply.sender);
        else if (post.source==="workbench-user") destination="群聊";
        else if (post.kind==="human-in" || (post.recipients==null && post.kind==="post")) destination="我";
      }
      const toMe=isReplyToUser(post,mine,system,destination,recipients);
      const mayFold=!mine && !toMe && !system && !post.confirmation && !post.application &&
        !post.authorizations?.length && !!destination &&
        !post.receipts.some(r=>r.work==="need_info" || ["blocked","delivery_uncertain","failed"].includes(r.delivery));
      // 全部撤回不能在摘要里露出原文。无回执的折叠行不需要做撤回判断。
      const cancelledForFold=mayFold && post.receipts.length>0 && isAllCancelled(post);
      const foldable=mayFold && !cancelledForFold;
      const toggle=()=>setExpanded(old=>{
        const next=new Set(old);
        if(!next.delete(post.id))next.add(post.id);
        return next;
      });
      if(foldable && !expanded.has(post.id))return <article className="chat-message chat-fold" key={post.id} data-message={post.id}>
        <button type="button" aria-expanded={false} onClick={toggle}>
          <span className="chat-sender-status" data-activity={sender?.activity} title={status}><span className="nav-dot"/></span>
          <strong>{senderName} → {destination}</strong><span className="fold-summary">{followupSummary}</span>
          {post.attachments.length>0&&<small>附件 {post.attachments.length}</small>}
          <time dateTime={post.createdAt}>{time(post.createdAt)}</time><span className="fold-control">展开</span>
        </button>
      </article>;
      const msgShortId=shortMessageId(post.id);
      const replyShortId=shortMessageId((reply ? reply.id : undefined) ?? post.replyTo);
      const {followupOf, body:displayText}=splitFollowupPrefix(post.text);
      const revocable=canReply && canCancelPost(post,mine,system);
      const dispatchable=canReply && canDispatchPost(post,topic);
      const withdrawn=mayFold ? cancelledForFold : isAllCancelled(post);
      function beginReply(answerChoice=false) {
        const raw=displayText.replace(/\s+/g," ").trim();
        const summary=raw.slice(0,48)+(raw.length>48?"…":"")||(post.attachments.length?`[${post.attachments.length} 个附件]`:"原消息");
        const handled=composeChat(topic,{kind:"reply",keys:[post.source],postId:post.id,sender:senderName,summary,answerChoice});
        if (!handled && answerChoice) notice("提问人当前不可联系，问题仍待确认。");
        else if (!handled) notice("暂时无法回复，请检查收件人和当前草稿。");
      }
      return <article className="chat-message" key={post.id} data-message={post.id} data-cards={groupCards?.map(c=>c.id).join(" ")} data-mine={mine} data-to-me={toMe} data-system={system} data-withdrawn={withdrawn||undefined}>
        <div className="chat-message-body">
          <header>{sender&&<span className="chat-sender-status" data-activity={sender.activity} title={status} role="img" aria-label={status}><span className="nav-dot"/></span>}
            <strong>{senderName}</strong>{destination&&<span className="chat-destination" title={"发给 "+destination}>
              → <span className={destination.startsWith("@")?"chat-address":undefined}>{destination}</span></span>}
            {toMe&&<span className="chat-role-badge" data-role="to-me">回我</span>}
            {post.topic!==topic&&<small>跨组</small>}
            {post.forwardedFrom&&<small>已转发</small>}
            <time dateTime={post.createdAt}>{time(post.createdAt)}</time>
            {msgShortId&&<span className="chat-msg-id" title={"消息 ID: "+post.id}>#{msgShortId}</span>}
            {!withdrawn && <div className="chat-message-actions">
              {members.has(post.source)&&<button className="text-button" type="button" title="查看终端" aria-label={"查看 "+post.sender+" 的终端"}
                onClick={()=>navigation.selectAgent(topic,post.source)}><WorkspaceIcon name="terminal"/></button>}
              <button className="text-button" type="button" title="复制消息" aria-label="复制消息"
                onClick={()=>void copyText(post.text).then(()=>toast("已复制消息","success"),e=>notice(e.message))}>复制</button>
            </div>}
            {foldable&&<button className="text-button fold-control" type="button" aria-expanded="true" onClick={toggle}>收起</button>}
          </header>
          {withdrawn ? <div className="chat-withdrawn-notice" role="status">已撤回此消息</div> : <>
          {reply?<button className="chat-quote" type="button" title={replyShortId?"跳转到原消息 #"+replyShortId:undefined} onClick={()=>findMessage(listRef.current,reply.id,el=>el.scrollIntoView({block:"center"}))}>
            {replyShortId&&<span className="chat-quote-id">#{replyShortId}</span>}
            <span className="chat-quote-text">回复 {addressLabel(reply.sender)} · {reply.text}</span>
          </button>:post.replyTo&&replyShortId?<span className="chat-quote chat-quote-orphan" title={"原消息 ID: "+post.replyTo}>
            <span className="chat-quote-id">#{replyShortId}</span>
            <span className="chat-quote-text">回复历史消息</span>
          </span>:null}
          {group?.requester&&<strong>向「{group.remote.name||group.user||"对端小组"}」发起协作申请</strong>}
          {followupOf && <div className="chat-followup-pill" title={"追加自原消息 #"+followupOf}>追加自 <span>#{followupOf}</span></div>}
          {!post.confirmation && <div className="chat-text"><ChatRichText text={displayText} marks={findChatTextMarks(displayText,
            post.receipts.flatMap(receipt=>[names.get(receipt.target)??"@"+receipt.name,"@"+receipt.name]),references)}/></div>}
          {post.application && (post.kind==="agent-application-outgoing"?
            <AgentApplication topic={topic} id={post.application} status={agentApplications.get(post.application)}/>:
            <ApplicationActions id={post.application} group={group} presence={groupPresence?.[post.application]}
              status={post.kind==="group-application"?group?.status:applications.get(post.application)} notice={notice}/>)}
          {post.authorizations?.map(approval=><UpdateApproval key={approval.id} approval={approval} notice={notice}/>)}
          {groupCards ? <ConfirmationBatch {...batch.props} cards={groupCards}/> :
            post.confirmation && <>
              {batch.props.issue?.id===post.confirmation.id&&<p className="confirmation-error" role="alert">{batch.props.issue.message}</p>}
              <UserConfirmationCard topic={topic} confirmation={post.confirmation} notice={notice} locked={batch.props.busy}
                onCustomReply={question && canAddress ? ()=>beginReply(true) : undefined}/>
            </>}
          {post.attachments.length>0&&<div className="chat-attachments">{post.attachments.map(file=>{
            const route=attachmentRoute(topic,post.id,file.key);
            const expired=file.expiresAt!=null && file.expiresAt*1000<=Date.now();
            if(expired) return <div className="ui-artifact chat-attachment" key={file.key}><span className="chat-attachment-name">{file.name} · 已过期</span></div>;
            return <div className="ui-artifact chat-attachment" key={file.key}>
              {raster.test(file.name)&&<button type="button" className="chat-image" aria-label={"预览 "+file.name}
                onClick={()=>locate(post,file)}><ApiImage lazy src={"/api"+route+"?view=inline"} alt={file.name}/></button>}
              <button type="button" className="chat-attachment-name" title={file.path??file.name}
                onClick={()=>locate(post,file)}><WorkspaceIcon name="docs"/><span>{file.name}</span></button>
              <div className="chat-attachment-tools">
                <button type="button" className="attachment-link" onClick={()=>locate(post,file)}>立即查看</button>
                {!remoteWorkbench&&<button type="button" className="attachment-link" onClick={()=>void request(route+"/open-folder",{method:"POST"}).catch(e=>notice((e as Error).message))}>打开文件夹</button>}
                <ApiDownload className="attachment-link" download={file.name} href={"/api"+route}>立即下载</ApiDownload>
              </div>
            </div>;
          })}</div>}
          {(post.receipts.length>0 || quickReply || followupKeys.length>0 || revocable || dispatchable || canReply&&post.canForward) && <div className="chat-message-footer">
            <Receipts post={post} presence={presence}/>
            {(quickReply||followupKeys.length>0||revocable||dispatchable||canReply&&post.canForward)&&<div className="chat-message-links">
              {quickReply&&<button type="button" className="text-button chat-quick-reply" aria-label={"回复给 "+quickReply}
                onClick={()=>beginReply()}>回复</button>}
              {revocable&&<button type="button" className="text-button chat-quick-reply chat-cancel-btn" disabled={cancellingIds.has(post.id)}
                onClick={()=>void withdrawPost(post)}>{cancellingIds.has(post.id)?"撤回中…":"撤回"}</button>}
              {dispatchable&&<button type="button" className="text-button chat-quick-reply" onClick={()=>{
                const raw=displayText.replace(/\s+/g," ").trim();
                const summary=raw.slice(0,48)+(raw.length>48?"…":"")||(post.attachments.length?`[${post.attachments.length} 个附件]`:"原消息");
                composeChat(topic,{kind:"dispatch",postId:post.id,summary,textOnly:post.attachments.length===0&&post.text.length<=8000});
              }}>补选收件人</button>}
              {followupKeys.length>0&&<button type="button" className="text-button chat-quick-reply" aria-label="追加补充到原收件人"
                onClick={()=>composeChat(topic,{kind:"followup",keys:followupKeys,postId:post.id,summary:followupSummary||"原消息"})}>追加</button>}
              {canReply&&post.canForward&&<button type="button" className="text-button chat-quick-reply" onClick={()=>{
                const raw=post.text.replace(/\s+/g," ").trim();
                const summary=raw.slice(0,48)+(raw.length>48?"…":"")||(post.attachments.length?`[${post.attachments.length} 个附件]`:"原消息");
                composeChat(topic,{kind:"forward",postId:post.id,summary,attachmentCount:post.attachments.length,
                  textOnly:post.attachments.length===0&&post.text.length<=8000});
              }}>转发</button>}
            </div>}
          </div>}
          <ChatReceiptTraces pending={pendingByWindow} topic={topic} postId={post.id} receipts={post.receipts.filter(r=>owners.has(r.id))} multipleTargets={post.receipts.length>1}/>
          </>}
        </div>
      </article>;
    }}
  </ChatWindow>;
}

export const ChatThread=memo(Thread);
