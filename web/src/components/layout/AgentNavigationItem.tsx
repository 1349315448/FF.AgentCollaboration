import { navigation } from "../../services/navigation";
import type { WindowView } from "../../store/workbenchStore";
import { LeaderFlag } from "./LeaderFlag";
import { RowActions } from "./RowActions";

export function AgentNavigationItem({view,tree=false,selected=false}:{view:WindowView;tree?:boolean;selected?:boolean}) {
  const {agent,activity,inbox}=view;
  const count=inbox.filter(message=>message.state==="pending"||message.state==="delivery_uncertain").length;
  const select=()=>navigation.selectAgent(agent.topicId,agent.id);
  const power=agent.online?"关闭终端":"启动终端";
  return <span className={tree?"tree-agent":"topic-agent-tag"} data-agent={agent.id} data-activity={activity}
    data-selection={selected?"current":undefined}
    onClick={event=>{if (!(event.target as Element).closest("button,[popover]")) select();}}>
    <span className="nav-dot" aria-hidden="true"/>
    <button type="button" className="member-name" title={"@"+agent.name} aria-current={selected?"page":undefined} onClick={select}>@{agent.name}</button>
    {agent.isLeader&&<LeaderFlag/>}
    {count>0&&<span className="agent-mail-count" data-uncertain={inbox.some(m=>m.state==="delivery_uncertain")}
      aria-label={count+" 条待处理投递"}>{count}</span>}
    <RowActions label={"@"+agent.name+"的操作"}>
      <button type="button" onClick={()=>navigation.configureAgent(agent.id)}>Agent 设置</button>
      <button type="button" onClick={()=>navigation.powerAgent(agent.id)}>{power}</button>
    </RowActions>
  </span>;
}
