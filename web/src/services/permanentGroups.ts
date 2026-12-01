export interface GroupRecipient {
  key:string; link:string; window:string; name:string; topic:string; user:string; engine?:string; leader:boolean; online:boolean;
}
export interface GroupPolicy {
  permissionMode:string; quotaMode:string; quotaLimit?:number|null; paused:boolean; allowUpload:boolean; used?:number; status?:string;
}
export interface GroupCollaborationView {
  id:string; topic:string; status:string; requester:boolean; connected:boolean; needsInvitation?:boolean; user:string; purpose:string;
  memberMode?:string; suggestedMember?:string; expiresAt?:number|null; members:string[]; policy:GroupPolicy & {nodeId:string}; remoteAllowsUpload:boolean; remoteQuota?:{remaining?:number|null};
  remote:{topic:string;name:string;leader:string;active:boolean;members:{id:string;name:string;online:boolean;engine:string}[]};
  recipients:GroupRecipient[];
}

export const groupStates:Record<string,string> = {
  applying:"申请中", pending:"待审批", approved:"协作中", paused:"已暂停", rejected:"已拒绝", revoked:"已解除"
};

export function groupConnectionLabel(group:GroupCollaborationView,presence?:string) {
  if (group.needsInvitation) return "需新邀请";
  if (group.connected) return "已连接";
  if(group.status!=="approved") return "未连接";
  if(presence==="online") return "正在同步";
  if(presence==="offline") return "对端离线";
  if(presence==="unavailable") return "状态暂不可用";
  return "正在重连";
}

export interface GroupCollaborationEntry {topicId:string;action:"invite"|"join"|"manage"}

export function openGroupCollaboration(id?:string,tab:"local"|"external"|"people"="external",member?:string,
  entry?:GroupCollaborationEntry) {
  window.dispatchEvent(new CustomEvent("ff:group-collaboration",{detail:{id,tab,member,entry}}));
}

export function approvedGroupRecipients(groups:GroupCollaborationView[]|undefined,topic:string,actor?:string) {
  return (groups??[]).filter(group=>group.topic===topic && group.status==="approved" &&
    (!actor||group.members.includes(actor))).flatMap(group=>group.recipients.map(recipient=>({
      ...recipient,connected:group.connected,nodeId:group.policy.nodeId,remoteTopic:group.remote.topic
    })));
}
