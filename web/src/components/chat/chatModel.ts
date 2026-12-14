import { peerAgentPresence, projectKey, remoteOnline } from "../../services/navigation";
import { crossProjectTopics, eligibleLocalGroups, groupLinkSides, includedMember } from "../../services/groupLinks";
import { engineNames } from "../../services/engines";
import { approvedGroupRecipients } from "../../services/permanentGroups";
import type { Activity, Snapshot, Topic, WindowView } from "../../store/workbenchStore";
import { agentActivity } from "../workspace/agentSupervision";
import type { SecretKind,SecretMetadata } from "../../services/secrets";

export interface ReceiptTraceSummary {
  available: boolean;
  live?: boolean;
  sharedTurn?: boolean;
  thoughtMs?: number;
  toolCount?: number;
  failedTools?: number;
  hasAnswer?: boolean;
}
export interface ReceiptTraceTool {
  name: string;
  category: string;
  status: string;
  elapsedMs?: number;
}
export interface ReceiptTraceDetail {
  summary?: ReceiptTraceSummary;
  reason?: string | null;
  thought?: string | null;
  tools?: ReceiptTraceTool[];
  answer?: string | null;
  truncated?: boolean;
  toolCounts?: Record<string, number>;
}
export interface Receipt { id:string; target:string; name:string; delivery:string; work?:string; acknowledged:boolean; retryCount?:number; stalledReason?:string|null; deliveredBy?:string|null; trace?:ReceiptTraceSummary }
export interface Attachment { name:string; key:string; project?:string; path?:string; expiresAt?:number|null }
export interface UpdateAuthorization { id:string; name:string; status:string; action:"apply"|"restart"; version:string; mode:"now"|"idle"; remembered?:boolean }
export interface ConfirmationChoice { id:string; label:string; style?:"default"|"primary"|"secondary"|"danger" }
export interface UserConfirmation {
  id:string; name:string; status:"pending"|"running"|"completed"|"failed"|"rejected"; canDecide:boolean;
  request:{kind:"approval"|"release_sign"|"local_command"|"secret_create"|"schedule_create"|"plugin_install"|"plugin_uninstall"|"plugin_grant";
    title:string; summary:string; confirmLabel:string; rejectLabel:string;
    details?:string; command?:string; workingDirectory?:string; riskNote?:string;
    secretName?:string; secretScope?:"project"|"global"; secretKind?:SecretKind;
    fields?:{label:string;value:string;code?:boolean}[]; choices?:ConfirmationChoice[];
    plugin?:{commands?:{name:string;command:string;args:string[]}[];missingSecrets?:string[];missingEnv?:string[]}};
  result?:{summary:string; exitCode?:number; output?:string; manifestPath?:string; manifestSha256?:string; choiceId?:string; secret?:SecretMetadata;
    schedule?:{id:string;name:string;target:string;kind:string;nextRunUtc?:number};
    plugin?:{ready?:boolean;missingSecrets?:string[];missingEnv?:string[]}};
}
export interface ChatPost {
  id:string; topic:string; source:string; sender:string; text:string; createdAt:string; replyTo?:string;
  attachments:Attachment[]; receipts:Receipt[]; recipients?:string[]; peerSeq?:number; kind?:string; application?:string; replyTopic?:string;
  authorizations?:UpdateAuthorization[];
  confirmation?:UserConfirmation;
  canForward?:boolean; forwardedFrom?:string;
}
export const confirmationStatus = (card:UserConfirmation) => ({
  pending: "待确认", running: "执行中…", rejected: "已拒绝", failed: "执行失败",
  completed: card.result?.choiceId ? "已选择" : card.request.kind==="release_sign" ? "已签名" : card.request.kind==="approval" ? "已确认" : card.request.kind==="secret_create" ? "已保存" : "执行完成"
})[card.status];
export type ChatFlight = ChatPost & {finalResult?:boolean};
export interface ChatArrival { topic:string; receipt:Receipt }
export interface ChatLink { id:string; name:string; leaderId?:string; leaderName?:string; peerMembers:string[]; peerMode:string }
export interface ChatPresence { activity:Activity; label?:string }
export interface ChatTarget { key:string; name:string; groupId?:string; groupName?:string; detail?:string; project?:string; engine?:string; activity?:Activity; status?:string; linked?:boolean; referenceOnly?:boolean; kind:"agent"|"human"|"group-user" }
export const deliveryLabels:Record<string,string> = {
  pending:"排队中", writing:"投递中", sent:"已发出", accepted:"对端已入队", delivered:"已接收",
  offered:"等待 CLI 领取", cli_queued:"已入 CLI 队列，待执行", pointer_sent:"等待领取正文", delivery_uncertain:"送达待核对", ignored:"已忽略", blocked:"已拦截", cancelled:"已撤回", superseded:"已覆盖",
  no_group:"对端小组不可用",quota_exceeded:"对端额度已用完",upload_disabled:"对端附件不可用",attachment_failed:"附件投递失败"
};
export const workLabels:Record<string,string> = {working:"处理中",replying:"回复中",need_info:"待补充",completed:"已完成",replied:"已回复"};
// 排队中的回执要能区分「对方还没开机」和「对方确实在忙」，避免误以为卡住。
export function deliveryLabel(receipt:Receipt, activity?:Activity) {
  if (receipt.delivery==="cancelled") return deliveryLabels.cancelled;
  if (receipt.acknowledged) return deliveryLabels.ignored;
  if (receipt.delivery==="delivered" && receipt.deliveredBy==="steer") return "已追加到当前轮次";
  if (receipt.delivery==="delivered" && receipt.deliveredBy==="batch") return "已合并送达";
  if (receipt.delivery==="delivered" && receipt.deliveredBy==="batch-steer") return "已合并追加";
  if (receipt.stalledReason) return "滞留待重推";
  if (receipt.delivery==="cli_queued" && (activity==="working" || activity==="waiting")) return "已入 CLI 队列（对方工作中）";
  if (receipt.delivery==="pending" && !receipt.acknowledged) {
    if (activity==="waking") return "正在唤醒";
    if (activity==="starting") return "等待开机";
    if (activity==="offline") return "等待上线";
    if (receipt.retryCount) return `自动重试中（${receipt.retryCount}/3）`;
    if (activity==="working" || activity==="reading") return "平台排队中";
  }
  if (receipt.retryCount && ["offered","writing","pointer_sent"].includes(receipt.delivery))
    return `自动重试中（${receipt.retryCount}/3）`;
  return deliveryLabels[receipt.delivery] ?? "投递失败";
}

export function chatArrivals(previous:ChatPost[],updated:Iterable<ChatPost>):ChatArrival[] {
  const known=new Map(previous.map(post=>[post.id,post]));
  const arrivals:ChatArrival[]=[];
  for (const post of updated) {
    if (post.replyTo || post.replyTopic) continue;
    const before=known.get(post.id);
    if (!before) continue;
    const waiting=new Set(before.receipts.filter(receipt=>receipt.delivery!=="delivered"&&!receipt.acknowledged).map(receipt=>receipt.id));
    for (const receipt of post.receipts)
      if (receipt.delivery==="delivered"&&!receipt.acknowledged&&waiting.has(receipt.id)) arrivals.push({topic:post.topic,receipt});
  }
  return arrivals;
}
export const position = (item:ChatPost) => item.createdAt + "/" + item.id;
export const sortPosts = (posts:ChatPost[]) => posts.sort((a,b)=>position(a).localeCompare(position(b)));
export interface ChatCancelResponse {
  cancelledCount: number;
  skipped: { id: string; target: string; reason: string }[];
  receipts: Receipt[];
  error: string | null;
}
export function canCancelPost(post:Pick<ChatPost,"confirmation"|"application"|"authorizations"|"receipts">, mine:boolean, system:boolean) {
  if (!mine || system || post.confirmation || post.application || (post.authorizations?.length ?? 0)>0) return false;
  return post.receipts.some(r=>r.delivery==="pending" || r.delivery==="offered");
}
export function isAllCancelled(post:Pick<ChatPost,"receipts">) {
  return post.receipts.length>0 && post.receipts.every(r=>r.delivery==="cancelled");
}
export function shortMessageId(id?:string) {
  const value = id?.trim() ?? "";
  return value ? value.slice(0, 8) : "";
}
export function splitFollowupPrefix(text:string): { followupOf?:string; body:string } {
  const trimmed = text.trimStart();
  if (!trimmed.startsWith("【追加补充（原消息 ")) return { body: text };
  let depth = 0;
  let end = -1;
  for (let i = 0; i < trimmed.length; i++) {
    if (trimmed[i] === "【") depth++;
    else if (trimmed[i] === "】") {
      depth--;
      if (depth === 0) { end = i; break; }
    }
  }
  if (end < 0) return { body: text };
  const head = trimmed.slice(0, end + 1);
  const idMatch = head.match(/原消息\s+([0-9a-f]{6,32})/i);
  const rest = trimmed.slice(end + 1).trimStart();
  return idMatch && rest ? { followupOf: idMatch[1].slice(0, 8), body: rest } : { body: text };
}
export function isReplyToUser(post:Pick<ChatPost,"kind">, mine:boolean, system:boolean, destination:string, recipients:string[]) {
  if (mine || system) return false;
  if (post.kind==="human-in") return true;
  if (recipients.some(name=>name==="工作台用户" || name==="我")) return true;
  return destination==="我" || destination.split("、").includes("我");
}
export function formatTraceSummary(trace:ReceiptTraceSummary) {
  if (!trace.available) return "终端详情已隐藏或不可用";
  const parts:string[]=[];
  if (trace.thoughtMs && trace.thoughtMs>0) {
    parts.push(trace.thoughtMs<1000 ? `思考 ${trace.thoughtMs}ms` : `思考 ${(trace.thoughtMs/1000).toFixed(1).replace(/\.0$/,"")}s`);
  }
  if (trace.toolCount && trace.toolCount>0) {
    const fail=trace.failedTools && trace.failedTools>0 ? `（${trace.failedTools} 项失败）` : "";
    parts.push(`工具 ${trace.toolCount} 次${fail}`);
  }
  if (trace.hasAnswer) parts.push("含终端回复");
  return parts.length ? parts.join(" · ") : "终端过程";
}
export function resolveTraceSummary(initial:ReceiptTraceSummary, detail?:ReceiptTraceDetail|null): ReceiptTraceSummary {
  if (!initial.available) return { ...initial, available: false, live: false };
  if (detail?.summary && !detail.summary.available) return { ...initial, ...detail.summary, available: false, live: false };
  if (!detail?.summary) return initial;
  return {
    ...detail.summary,
    ...initial,
    available: initial.available && detail.summary.available,
    live: initial.live === false ? false : detail.summary.live ?? initial.live
  };
}
export function mergePosts(older:ChatPost[], latest:ChatPost[]) {
  const earliest = latest.at(-1);
  return sortPosts(earliest ? [...older.filter(p=>position(p)<position(earliest)),...latest] : []);
}
export function groupLinks(snapshot:Snapshot|undefined,topic:Topic): ChatLink[] {
  const links = new Map(groupLinkSides(snapshot?.groupLinks,topic.id).map(link=>[link.id,link]));
  if (!links.size) return [];
  return eligibleLocalGroups(snapshot,topic).filter(group=>links.has(group.id)).map(group=>{
    const leader=snapshot?.windows.find(view=>view.agent.id===group.leaderWindowId)?.agent;
    return {id:group.id,name:group.name,leaderId:leader?.id,leaderName:leader?.name,peerMembers:links.get(group.id)!.peerMembers,peerMode:links.get(group.id)!.peerMode};
  });
}

function localTarget(view:WindowView, name:string, detail?:string): ChatTarget {
  const {agent}=view;
  return {key:agent.id,name,detail,engine:engineNames[agent.engine]??agent.engine,activity:agentActivity(view),kind:"agent"};
}

const available = (target:ChatTarget) => target.activity!=null && target.activity!=="offline" && target.activity!=="finished";
const onlineFirst = (a:ChatTarget,b:ChatTarget) => Number(available(b))-Number(available(a));

interface UserRoute { link:string; connected:boolean; target:ChatTarget; destination?:string }

function nodePresence(snapshot:Snapshot,routes:UserRoute[]):Pick<ChatTarget,"activity"|"status"> {
  const presence=snapshot.federation?.presence;
  const online=routes.some(route=>presence?.[route.link]==="online" || presence?.[route.link]!=="offline" && route.connected);
  if (online) return {activity:"idle",status:"在线"};
  if (routes.some(route=>presence?.[route.link]==="offline")) return {activity:"offline",status:"对端离线"};
  const unavailable=routes.some(route=>presence?.[route.link]==="unavailable");
  return {activity:"offline",status:unavailable?"状态暂不可用":"断联"};
}

function agentTargets(snapshot:Snapshot,topic:Topic,links:ChatLink[]): ChatTarget[] {
  const otherProjects = crossProjectTopics(snapshot,topic);
  const rosters = new Map<string,WindowView[]>();
  for (const view of snapshot.windows) {
    const id=view.agent.topicId;
    if (!rosters.has(id)) rosters.set(id,[]);
    rosters.get(id)!.push(view);
  }
  const byProject=new Map<string,ChatTarget[]>();
  const currentLinks=new Map(links.filter(link=>topic.leaderWindowId && link.leaderId).map(link=>[link.id,link]));
  function canAddress({agent}:WindowView) {
    if (agent.dedicatedReadOnly) return false;
    if (agent.topicId===topic.id || otherProjects.has(agent.topicId)) return true;
    const link=currentLinks.get(agent.topicId);
    return !!link && includedMember(link.peerMode,link.peerMembers,agent.id,agent.id===link.leaderId);
  }
  const otherTopics=(snapshot.topics??[]).filter(group=>group.id!==topic.id && group.status==="active");
  for (const owner of [topic,...otherTopics]) {
    const project=projectKey(owner.project??"");
    if (!byProject.has(project)) byProject.set(project,[]);
    const agents=byProject.get(project)!;
    const seen=new Set<string>();
    function section(groupId:string,groupName:string,rows:ChatTarget[]) {
      for (const target of rows.sort(onlineFirst)) {
        if (seen.has(target.key)) continue;
        seen.add(target.key);
        agents.push({...target,project:owner.project,groupId,groupName});
      }
    }
    const own=owner.id===topic.id;
    const label=own?"本组":owner.name+" · ";
    const prefix=own?"@":"@"+owner.name+"/";
    const members:ChatTarget[]=(rosters.get(owner.id)??[]).map(view=>({
      ...localTarget(view,prefix+view.agent.name),referenceOnly:!canAddress(view)
    }));
    for (const remote of snapshot.federation?.remotes??[]) {
      if (remote.topicId!==owner.id || remote.status!=="approved") continue;
      const {activity,label:status}=peerAgentPresence(remoteOnline(remote),remote.connected,remote.activity);
      members.push({key:remote.id,name:prefix+remote.agentName,detail:remote.nodeName+" · 外部 Agent",kind:"agent",
        linked:true,activity,status,referenceOnly:!own});
    }
    section(owner.id+"/members",label+"成员",members);

    const partners:ChatTarget[]=[];
    for (const link of own?links:groupLinks(snapshot,owner)) {
      if (link.id===topic.id) continue;
      const participants=(rosters.get(link.id)??[]).filter(({agent})=>includedMember(link.peerMode,link.peerMembers,agent.id,agent.id===link.leaderId));
      for (const view of participants) partners.push({
        ...localTarget(view,"@"+link.name+"/"+view.agent.name,view.agent.id===link.leaderId?"合作组长":"合作成员"),
        linked:true,referenceOnly:!canAddress(view)
      });
    }
    for (const person of approvedGroupRecipients(snapshot.federation?.groups,owner.id)) {
      if (!person.engine) continue;
      const {activity,label:status}=peerAgentPresence(person.online,person.connected,person.activity);
      partners.push({key:person.key,name:prefix+person.name,detail:[person.topic,person.user].filter(Boolean).join(" · "),
        engine:engineNames[person.engine]??person.engine,kind:"agent",activity,status,linked:true,referenceOnly:!own});
    }
    section(owner.id+"/partners",own?"协作小组":label+"协作小组",partners);
  }
  return [...byProject.values()].flat();
}

export function chatTargets(snapshot:Snapshot|undefined,topic:Topic,links:ChatLink[]): ChatTarget[] {
  if (!snapshot) return [];
  const users = new Map<string,UserRoute[]>();
  function addUser(nodeId:string,route:UserRoute) {
    const node=nodeId||route.link;
    const existing=users.get(node);
    if (existing) existing.push(route);
    else users.set(node,[route]);
  }
  for (const recipient of approvedGroupRecipients(snapshot.federation?.groups,topic.id)) {
    const target={key:recipient.key,name:"@"+recipient.name,detail:recipient.topic+" · "+recipient.user};
    if (!recipient.engine) {
      addUser(recipient.nodeId,{link:recipient.link,connected:recipient.connected,destination:"topic:"+recipient.remoteTopic,
        target:{...target,kind:"group-user"}});
    }
  }
  for (const remote of snapshot.federation?.remotes ?? []) {
    if (remote.topicId!==topic.id || remote.status!=="approved") continue;
    if (topic.leaderWindowId&&!remote.deniedAgentIds?.includes(topic.leaderWindowId))
      addUser(remote.nodeId,{link:remote.id,connected:remote.connected,
        target:{key:"remote:"+remote.id,name:"@"+remote.nodeName+" · 用户",detail:"跨端用户",kind:"human"}});
  }
  for (const grant of snapshot.federation?.grants ?? []) {
    if (!topic.leaderWindowId || grant.windowId!==topic.leaderWindowId || grant.status!=="approved" || grant.paused) continue;
    const contacts=snapshot.federation?.contacts?.filter(c=>c.grantId===grant.id&&c.canMention)??[];
    if (!contacts.length) {
      addUser(grant.nodeId,{link:grant.id,connected:grant.connected,
        target:{key:"grant:"+grant.id,name:"@"+grant.nodeName+" · 用户",detail:"跨端用户",kind:"human"}});
    } else {
      for (const contact of contacts)
        addUser(grant.nodeId,{link:grant.id,connected:grant.connected,
          destination:contacts.length>1?"contact:"+contact.id:undefined,
          target:{key:"grant:"+grant.id+":"+contact.id,name:"@"+grant.nodeName+" · 用户",
            detail:"跨端用户 · "+(contact.groupName??contact.name),kind:"human"}});
    }
  }
  const people:ChatTarget[]=[];
  for (const routes of users.values()) {
    routes.sort((a,b)=>Number(b.connected)-Number(a.connected));
    const destinations=new Map<string,ChatTarget>();
    for (const route of routes) {
      if (route.destination && !destinations.has(route.destination)) destinations.set(route.destination,route.target);
    }
    // 同一节点已有明确的小组地址时，合并没有指定小组的重复用户入口。
    const selected=destinations.size?[...destinations.values()]:[routes[0].target];
    const presence=nodePresence(snapshot,routes);
    people.push(...selected.map(target=>({...target,...presence})));
  }
  return [...agentTargets(snapshot,topic,links),...people.sort(onlineFirst)];
}
