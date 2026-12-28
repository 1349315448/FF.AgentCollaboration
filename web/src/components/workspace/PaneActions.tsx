import { useId, useRef, useState, type ReactNode } from "react";
import { openDshCredentialsDialog } from "../../runtime/engine-login.js";
import { setAgentAvatar, useStoredAvatar } from "../../services/agentAvatars";
import { navigation } from "../../services/navigation";
import { useWorkbench } from "../../store/workbenchStore";
import { AvatarPicker } from "../common/AvatarPicker";
import { TopicLeaderButton } from "../dialogs/TopicLeaderDialog";
import { HandoffSessionButton } from "../dialogs/HandoffSessionDialog";
import { PeerBadge } from "../federation/Federation";
import { WorkspaceIcon } from "../layout/WorkspaceIcon";

export function PaneActions({id, card=false, children}:{id?:string;card?:boolean;children?:ReactNode}) {
  const menuId=useId();
  const menu=useRef<HTMLDivElement>(null);
  const [showAvatars, setShowAvatars] = useState(false);
  const storedAvatar = useStoredAvatar(id);
  const { snapshot } = useWorkbench();
  const agent = id ? snapshot?.windows.find(item => item.agent.id === id)?.agent : undefined;
  return <>
    <button type="button" className={card?"text-button workstation-more":"text-button pane-header-more"}
      popoverTarget={menuId} aria-label={card?"更多工位操作":"更多头部操作"}
      onClick={event=>{event.stopPropagation(); setShowAvatars(false);}}>{card?"⋯":"更多 ▾"}</button>
    <div id={menuId} className="pane-header-more-menu" ref={menu} popover="auto"
      aria-label={card?"更多工位操作":"更多头部操作"} onClick={event=>{
        event.stopPropagation();
        if ((event.target as Element).closest("[data-keep-open]")) return;
        if ((event.target as Element).closest("button:not(:disabled)") && menu.current?.matches(":popover-open"))
          menu.current.hidePopover();
      }}>
      {id && <><TopicLeaderButton agentId={id} /><PeerBadge id={id}/></>}
      {agent?.engine === "dsh" && <button className="text-button" type="button"
        onClick={()=>void openDshCredentialsDialog(agent.project)}>配置 API Key</button>}
      {id && <button className="text-button" type="button" data-keep-open=""
        aria-expanded={showAvatars} onClick={()=>setShowAvatars(v=>!v)}>切换形象 {showAvatars?"▴":"▾"}</button>}
      {id && showAvatars && <div className="pane-avatar-panel" data-keep-open="">
        <AvatarPicker compact value={storedAvatar} onChange={next=>{
          setAgentAvatar(id, next);
          if (menu.current?.matches(":popover-open")) menu.current.hidePopover();
        }} />
      </div>}
      <button className="text-button pane-sessions" type="button" onClick={()=>id && navigation.showAgentHistory(id)}>会话记录</button>
      {id && <HandoffSessionButton agentId={id} />}
      <button className="text-button pane-settings" type="button" onClick={()=>id && navigation.configureAgent(id)}><WorkspaceIcon name="settings"/>Agent 设置</button>
      {children}
      <button className="ui-button ui-button--danger ui-button--compact close-pane" type="button" onClick={()=>id && navigation.removeAgent(id)}>移除 Agent</button>
    </div>
  </>;
}
