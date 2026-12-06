import { useEffect, useState } from "react";
import { request } from "../../services/api";
import { useWorkbench } from "../../store/workbenchStore";

type Permissions = {allowSecretManage:boolean; allowSecretAccess:boolean};

export function AgentSecretPermissions({id}:{id:string}) {
  const agent=useWorkbench().snapshot?.windows.find(window=>window.agent.id===id)?.agent;
  const manage=agent?.allowSecretManage===true, access=agent?.allowSecretAccess===true;
  const [permissions,setPermissions]=useState<Permissions>({allowSecretManage:manage,allowSecretAccess:access});
  const [busy,setBusy]=useState(false);
  const [notice,setNotice]=useState("");
  useEffect(()=>setPermissions({allowSecretManage:manage,allowSecretAccess:access}),[manage,access]);

  async function save() {
    setBusy(true);setNotice("");
    try {
      await request(`/windows/${id}/secret-permissions`,{method:"PUT",body:permissions});
      setNotice("密钥权限已保存。开启访问后，重启终端可加载相关 MCP。");
    } catch(error) {setNotice((error as Error).message);}
    finally {setBusy(false);}
  }

  if(!agent) return null;
  return <fieldset className="secret-permissions" disabled={agent.dedicatedReadOnly||busy}>
    <legend>密钥权限</legend>
    <label><input type="checkbox" checked={permissions.allowSecretManage}
      onChange={event=>setPermissions({...permissions,allowSecretManage:event.target.checked})}/> 允许操作密钥管理器（查名称、申请创建）</label>
    <label><input type="checkbox" checked={permissions.allowSecretAccess}
      onChange={event=>setPermissions({...permissions,allowSecretAccess:event.target.checked})}/> 允许访问密钥管理器（供受信 MCP 使用）</label>
    <button type="button" className="ui-button ui-button--secondary ui-button--compact" onClick={()=>void save()}
      disabled={permissions.allowSecretManage===manage&&permissions.allowSecretAccess===access}>保存密钥权限</button>
    {agent.dedicatedReadOnly ? <small>专用审阅窗格禁用密钥权限</small> : <small role="status">{notice}</small>}
  </fieldset>;
}
