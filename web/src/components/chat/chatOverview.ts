import { deliveryLabel, isAllCancelled, splitFollowupPrefix, type ChatPost, type ChatPresence } from "./chatModel";

export type OverviewEntry = {post:ChatPost; label:string; meta:string};

// 只合并宿主确认属于同一轮的回执。旧服务缺标识时保留独立详情。
export function traceOwners(posts:ChatPost[]) {
  const owners=new Map<string,string>();
  for(const post of posts) for(const r of post.receipts) {
    if(!r.trace || r.delivery==="cancelled")continue;
    const key=r.trace.available && r.trace.turnKey;
    owners.set(key ? r.target+":"+key : r.id,r.id);
  }
  return new Set(owners.values());
}

export function chatOverview(posts:ChatPost[],presence:Map<string,ChatPresence>) {
  const pending:OverviewEntry[]=[], files:OverviewEntry[]=[];
  const activeAgents=new Set<string>();
  const liveTasks:OverviewEntry[]=[];
  for(const post of [...posts].reverse()){
    if(isAllCancelled(post))continue;
    if(post.confirmation?.status==="pending")
      pending.push({post,label:post.confirmation.request.title,meta:"待确认"});
    for(const auth of post.authorizations??[])
      if(auth.status==="pending")pending.push({post,label:auth.name,meta:"待授权"});
    const label=splitFollowupPrefix(post.text).body.replace(/\s+/g," ").trim() || post.sender;
    const names:string[]=[];
    for(const r of post.receipts){
      if(r.acknowledged || r.delivery==="cancelled" || r.work==="completed" || r.work==="replied")continue;
      const act=presence.get(r.target)?.activity;
      const reason=r.stalledReason ? "发送停滞" : r.delivery==="delivery_uncertain" ? "送达待核对" :
        r.work==="need_info" ? "待补充" :
        ["failed","blocked","no_group","quota_exceeded","upload_disabled","attachment_failed"].includes(r.delivery)
          ? deliveryLabel(r,act) : null;
      if(reason){
        pending.push({post,label:r.name+" · "+reason,meta:"查看消息"});
        continue;
      }
      const running=r.trace?.running ?? (r.work==="working" || r.work==="replying");
      if(running && act!=="offline" && act!=="finished" && !activeAgents.has(r.target)){
        activeAgents.add(r.target);
        names.push(r.name);
      }
    }
    if(names.length)liveTasks.push({post,label,meta:names.join("、")});
    for(const file of post.attachments)
      if(files.length<5)files.push({post,label:file.name,meta:post.sender});
  }
  return {pending,liveTasks,files};
}
