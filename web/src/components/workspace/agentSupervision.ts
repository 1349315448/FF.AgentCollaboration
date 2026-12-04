import type { Snapshot, WindowView } from "../../store/workbenchStore";

export type Supervision = "offline" | "starting" | "reading" | "idle" | "working" | "attention" | "review" | "danger";

export interface AgentSupervision {
  supervision:Supervision;
  status:string;
  statusDetail?:string;
  replyCount?:number;
}

export function supervisionStatus(view:WindowView, snapshot?:Snapshot):AgentSupervision {
  const {agent,inbox,activity}=view;
  const federation=snapshot?.federation;
  if (inbox.some(item=>!item.acknowledged && item.stalledReason))
    return {supervision:"danger",status:"滞留待重推",statusDetail:"窗格内可重推或撤回滞留消息"};
  if (inbox.some(item=>!item.acknowledged && item.state==="delivery_uncertain" && !["cli-queued","pty-pointer"].includes(item.nativeOffer ?? "")))
    return {supervision:"danger",status:"待核对",statusDetail:"有消息送达待核对"};
  if (activity==="waiting")
    return {supervision:"attention",status:"待介入",statusDetail:"终端等待审批或选择"};
  if (federation?.grants.some(grant=>grant.windowId===agent.id && grant.status==="pending") ||
      federation?.attachmentApprovals?.some(item=>item.agentId===agent.id) ||
      snapshot?.teamProposals?.some(item=>item.leaderWindowId===agent.id && item.status==="pending"))
    return {supervision:"attention",status:"待介入",statusDetail:"有申请待审批"};
  const replies=inbox.filter(item=>item.replyTo && !item.acknowledged);
  const replyCount=replies.filter(item=>item.finalReply!==false).length;
  if (replyCount)
    return {supervision:"review",status:"待验收",statusDetail:"有未领取的结果回信",replyCount};
  if (replies.length)
    return {supervision:"attention",status:"待介入",statusDetail:"有未领取的进度回信"};
  if (activity==="waking") return {supervision:"starting",status:"正在唤醒",statusDetail:"收到消息，正在启动终端与加载会话"};
  if (!agent.online) return {supervision:"offline",status:"离线"};
  if (activity==="starting") return {supervision:"starting",status:"开机中",statusDetail:"正在启动终端与加载会话"};
  if (activity==="reading") return {supervision:"reading",status:"正在查看信息",statusDetail:"消息已投递，等待 Agent 开始处理"};
  return activity==="working" ? {supervision:"working",status:"工作中"} : {supervision:"idle",status:"空闲",statusDetail:view.deliveryWait??undefined};
}
