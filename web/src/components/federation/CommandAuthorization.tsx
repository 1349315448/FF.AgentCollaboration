import { useId } from "react";
import type { GroupCollaborationView } from "../../services/permanentGroups";

export function CommandAuthorizationChoice({checked, disabled, onChange}:{
  checked:boolean; disabled?:boolean; onChange:(checked:boolean)=>void;
}) {
  const description=useId();
  return <div className="group-command-choice">
    <label><input type="checkbox" aria-describedby={description} checked={checked} disabled={disabled}
      onChange={event=>onChange(event.target.checked)}/>指挥授权</label>
    <small id={description}>仅用于信任的设备。对方可向本组全部可协作成员派单、传文件，次数不限。关闭后恢复原限制。</small>
  </div>;
}

export function CommandAuthorizationBadge({group}:{group:GroupCollaborationView}) {
  if (group.status!=="approved" && group.status!=="paused") return null;
  const local=group.policy.commandAuthorized===true, remote=group.remoteCommandAuthorized===true;
  if (!local && !remote) return null;
  const direction=local && remote ? "双向已开启" : local ? "已授权对方指挥本组" : "对方已授权本组指挥";
  return <small className="group-command-badge" title={direction}>指挥授权</small>;
}
