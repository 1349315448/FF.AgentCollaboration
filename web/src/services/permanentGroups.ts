import { command } from "../store/channel";
import {request} from "./api";
import {confirmAction} from "./feedback";
import type {Activity} from "../store/workbenchStore";

export interface GroupRecipient {
  key:string; link:string; window:string; name:string; topic:string; user:string; engine?:string; leader:boolean; online:boolean;
  activity?:Activity|null;
}
export interface GroupPolicy {
  permissionMode:string; quotaMode:string; quotaLimit?:number|null; paused:boolean; allowUpload:boolean; used?:number; status?:string; commandAuthorized?:boolean;
}
export interface GroupSelection {
  members:string[]; memberMode:string; expiresAt?:number|null; policy:GroupPolicy & {confirmWrite?:boolean}; commandAuthorized?:boolean;
}
export interface ShareTemplate {
  id:string; windowId:string; topicId:string; purpose:string; connection:string;
  selection?:GroupSelection|null; expiresAt?:number|null;
}
export interface GroupCollaborationView {
  id:string; topic:string; status:string; requester:boolean; connected:boolean; needsInvitation?:boolean; user:string; purpose:string;
  memberMode?:string; suggestedMember?:string; expiresAt?:number|null; members:string[]; policy:GroupPolicy & {nodeId:string}; remoteAllowsUpload:boolean; remoteQuota?:{remaining?:number|null};
  remote:{topic:string;name:string;leader:string;active:boolean;repliesOnly?:boolean;members:{id:string;name:string;online:boolean;engine:string}[]};
  recipients:GroupRecipient[];
  configuredMembers?:string[]; remoteCommandAuthorized?:boolean;
  proposal?:GroupSelection|null;
}

export const groupStates:Record<string,string> = {
  applying:"申请中", pending:"待审批", approved:"协作中", paused:"已暂停", rejected:"已拒绝", revoked:"已解除"
};

export function isOneWayClient(group:Pick<GroupCollaborationView,"memberMode">) {
  return group.memberMode==="client";
}

export function isOneWayProvider(group:Pick<GroupCollaborationView,"remote">) {
  return group.remote?.repliesOnly===true;
}

export function groupDirectionLabel(group:Pick<GroupCollaborationView,"memberMode"|"remote">) {
  if (isOneWayClient(group)) return "我接入";
  if (isOneWayProvider(group)) return "我开放";
  return "双向协作";
}

export function groupConnectionLabel(group:GroupCollaborationView,presence?:string) {
  if (group.needsInvitation) return "需要新链接";
  if (group.status==="paused") return "已暂停";
  if (group.connected) return "已连接";
  if(group.status!=="approved") return "未连接";
  if(presence==="online") return "正在同步";
  if(presence==="offline") return "对端离线";
  if(presence==="unavailable") return "状态暂不可用";
  return "正在重连";
}

export function canWithdrawGroupApplication(group:GroupCollaborationView) {
  return group.requester && (group.status==="applying" || group.status==="pending");
}

export function collaborationDecisionLabel(group:Pick<GroupCollaborationView,"requester"|"status"|"needsInvitation">) {
  if (group.requester && group.needsInvitation) return "链接已过期，需对方重新分享链接";
  switch (group.status) {
    case "applying":
    case "pending": return group.requester?"等待对方审核":"待审核";
    case "approved":
    case "paused": return group.requester?"对方已同意":"已同意";
    case "rejected": return group.requester?"对方已拒绝":"已拒绝";
    case "revoked": return "已解除协作";
    default: return groupStates[group.status]??group.status;
  }
}

export function parseGroupShare(value:string) {
  let link:URL;
  try { link=new URL(value.trim()); } catch { return null; }
  if (link.protocol!=="ffcp:" || !link.hostname || link.username || link.password ||
      !/^\/(share|signal)\/[^/]+$/.test(link.pathname)) return null;
  const name=link.searchParams.get("ffGroup")?.slice(0,100);
  const purpose=link.searchParams.get("ffPurpose")?.slice(0,300);
  const suggestedMember=link.searchParams.get("ffMember")??(!name?link.searchParams.get("window"):null);
  if (name) link.searchParams.set("ffGroup",name);
  link.searchParams.delete("ffMember");
  link.searchParams.delete("ffPurpose");
  return {url:link.href,name:name||link.searchParams.get("agent")||link.hostname,purpose,suggestedMember,
    transport:link.pathname.startsWith("/signal/")?"跨内网":"直连"};
}

export async function endGroupCollaboration(group:GroupCollaborationView) {
  const withdraw=canWithdrawGroupApplication(group);
  const label=withdraw?"撤回申请":"解除连接";
  const prompt=withdraw?"撤回这条协作申请？":isOneWayClient(group)?"解除后将无法使用对方开放的 Agent。":isOneWayProvider(group)?
    "解除后对方将无法使用本组 Agent。":"解除双向连接后，双方都将停止协作。再次协作需要重新申请。";
  if (!await confirmAction(prompt,{title:label,confirmLabel:label,danger:true})) return false;
  await request("/peers/groups/"+group.id,{method:"PUT",body:{memberMode:group.memberMode,members:group.members,
    policy:{...group.policy,action:"revoke"}}});
  return true;
}

export interface GroupCollaborationEntry {topicId:string;action:"share"|"join"|"manage";link?:string}

export type CollaborationRequest={id?:string;tab:"local"|"external"|"people";member?:string;entry?:GroupCollaborationEntry};
const collaboration=command<CollaborationRequest>();
export const bindCollaboration=collaboration.bind;
export function openGroupCollaboration(id?:string,tab:"local"|"external"|"people"="external",member?:string,
  entry?:GroupCollaborationEntry) {
  return collaboration.request({id,tab,member,entry});
}

export function approvedGroupRecipients(groups:GroupCollaborationView[]|undefined,topic:string,actor?:string) {
  return (groups??[]).filter(group=>group.topic===topic && group.status==="approved" &&
    (!actor||group.memberMode==="client"||group.members.includes(actor))).flatMap(group=>group.recipients.map(recipient=>({
      ...recipient,connected:group.connected,nodeId:group.policy.nodeId,remoteTopic:group.remote.topic
    })));
}
