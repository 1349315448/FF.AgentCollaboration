import type { Activity, Snapshot, WindowView } from "../../store/workbenchStore";

export type Supervision = "offline" | "starting" | "reading" | "idle" | "working" | "attention";

export const supervisionByActivity:Record<Activity,Supervision> = {
  offline:"offline", idle:"idle", starting:"starting", waking:"starting",
  reading:"reading", working:"working", waiting:"attention", finished:"idle"
};

export interface AgentBadge {
  tone:"attention"|"review"|"danger";
  label:string;
  detail:string;
}

export interface AgentSupervision {
  supervision:Supervision;
  status:string;
  statusDetail?:string;
  backgroundWorking?:boolean;
  badge?:AgentBadge;
}

export function agentActivity({agent,activity,backgroundWorking}:Pick<WindowView,"agent"|"activity"|"backgroundWorking">):Activity {
  if (activity==="waking") return activity;
  if (!agent.online) return "offline";
  return activity==="idle" && backgroundWorking ? "working" : activity;
}

function messageBadge(view:WindowView,snapshot?:Snapshot):AgentBadge|undefined {
  const {agent,inbox}=view;
  const federation=snapshot?.federation;
  if (inbox.some(item=>!item.acknowledged && item.stalledReason))
    return {tone:"danger",label:"滞留待重推",detail:"窗格内可重推或撤回滞留消息"};
  if (inbox.some(item=>!item.acknowledged && item.state==="delivery_uncertain" && !["cli-queued","pty-pointer"].includes(item.nativeOffer ?? "")))
    return {tone:"danger",label:"待核对",detail:"有消息送达待核对"};
  if (federation?.grants.some(grant=>grant.windowId===agent.id && grant.status==="pending") ||
      federation?.attachmentApprovals?.some(item=>item.agentId===agent.id) ||
      snapshot?.teamProposals?.some(item=>item.leaderWindowId===agent.id && item.status==="pending"))
    return {tone:"attention",label:"待介入",detail:"有申请待审批"};
  const replies=inbox.filter(item=>item.replyTo && !item.acknowledged);
  if (replies.some(item=>item.finalReply!==false))
    return {tone:"review",label:"待验收",detail:"有未领取的结果回信"};
  if (replies.length)
    return {tone:"attention",label:"待介入",detail:"有未领取的进度回信"};
}

export function supervisionStatus(view:WindowView, snapshot?:Snapshot):AgentSupervision {
  const badge=messageBadge(view,snapshot);
  const activity=agentActivity(view);
  const supervision=supervisionByActivity[activity];
  switch(activity) {
    case "waking": return {supervision,status:"正在唤醒",statusDetail:"收到消息，正在启动终端与加载会话",badge};
    case "offline": return {supervision,status:"离线",badge};
    case "starting": return {supervision,status:"开机中",statusDetail:"正在启动终端与加载会话",badge};
    case "reading": return {supervision,status:"正在查看信息",statusDetail:"消息已投递，等待 Agent 开始处理",badge};
    case "working": return view.activity==="idle" && view.backgroundWorking
      ? {supervision,status:"后台执行中",statusDetail:"终端已待命，仍有正在执行的任务",backgroundWorking:true,badge}
      : {supervision,status:"工作中",badge};
    case "waiting": return {supervision,status:"待介入",statusDetail:"终端等待审批或选择",badge};
    default: return {supervision,status:"空闲",statusDetail:view.deliveryWait??undefined,badge};
  }
}
