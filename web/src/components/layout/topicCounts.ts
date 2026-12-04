import type { useWorkbench } from "../../store/workbenchStore";
import { remoteOnline } from "../../services/navigation";

type Workbench = ReturnType<typeof useWorkbench>;

export function topicCounts(id:string,rosters:Workbench["rosters"],snapshot:Workbench["snapshot"]) {
  const roster = rosters.get(id);
  const members = roster?.members ?? [];
  const remotes = snapshot?.federation?.remotes.filter(remote=>remote.topicId===id) ?? [];
  return {
    online:members.filter(member=>member.agent.online).length+remotes.filter(remoteOnline).length,
    total:members.length+remotes.length,
    unread:roster?.unread??0,
  };
}
