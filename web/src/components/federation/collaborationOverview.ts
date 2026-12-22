import {canWithdrawGroupApplication,type GroupCollaborationView} from "../../services/permanentGroups";

export function groupSections(groups:GroupCollaborationView[],topic:string,search:string) {
  const review:GroupCollaborationView[]=[],waiting:GroupCollaborationView[]=[],current:GroupCollaborationView[]=[],history:GroupCollaborationView[]=[];
  const ids=new Set<string>();
  const query=search.trim().toLowerCase();
  for (const group of groups) {
    if (group.topic!==topic || ids.has(group.id)) continue;
    ids.add(group.id);
    if (["revoked","rejected"].includes(group.status)) { history.push(group); continue; }
    if (query && ![group.remote.name,group.user,group.purpose,...group.remote.members.map(m=>m.name)]
      .some(text=>text?.toLowerCase().includes(query))) continue;
    if (canWithdrawGroupApplication(group)) waiting.push(group);
    else if(group.status==="pending") review.push(group);
    else current.push(group);
  }
  return {review,waiting,current,history};
}
