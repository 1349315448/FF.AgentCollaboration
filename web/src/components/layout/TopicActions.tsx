import {navigation} from "../../services/navigation";
import {openGroupCollaboration} from "../../services/permanentGroups";
import {useWorkbench,type Topic} from "../../store/workbenchStore";
import {RowActions} from "./RowActions";

export function TopicActions({topic}:{topic:Topic}) {
  const {snapshot}=useWorkbench();
  const active=topic.status==="active";
  const proposal=snapshot?.teamProposals?.some(item=>item.topicId===topic.id&&item.status==="pending");
  return <RowActions label={topic.name+"的操作"}>
    <button type="button" onClick={()=>navigation.editTopic(topic.id)}>小组设置</button>
    {active&&<>
      <button type="button" onClick={()=>openGroupCollaboration(undefined,"local",undefined,{topicId:topic.id,action:"manage"})}>协作管理</button>
      <button type="button" disabled={!topic.leaderWindowId} onClick={()=>openGroupCollaboration(undefined,"external",undefined,{topicId:topic.id,action:"invite"})}>邀请小组合作</button>
      {proposal&&<button type="button" onClick={()=>window.dispatchEvent(new CustomEvent("ff:team-proposal",{detail:topic.id}))}>团队提案</button>}
    </>}
    <button type="button" onClick={()=>navigation.archiveTopic(topic.id)}>{active?"归档":"重开"}</button>
    {!active&&<button type="button" className="danger" onClick={()=>navigation.removeTopic(topic.id)}>删除</button>}
  </RowActions>;
}
