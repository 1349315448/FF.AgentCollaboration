import { useEffect, useState } from "react";
import { request } from "../../services/api";
import { useWorkbench } from "../../store/workbenchStore";
import { PlatformUpdates } from "../layout/PlatformUpdates";
import { WorkspaceIcon } from "../layout/WorkspaceIcon";

export const settingsLabels = {
  general:"常规与外观", devices:"远程与设备", email:"邮件提醒", voice:"语音助手", engines:"CLI 引擎",
  plugins:"插件管理", mcps:"MCP 管理", skills:"Skills 管理", secrets:"变量配置", connection:"协作连接", shortcuts:"快捷键",
};
export type SettingsCategory = keyof typeof settingsLabels;

const groups: { title: string; categories: SettingsCategory[] }[] = [
  { title:"常用", categories:["general","devices","email","voice"] },
  { title:"能力与连接", categories:["engines","plugins","mcps","skills","secrets","connection","shortcuts"] },
];
const descriptions: Record<SettingsCategory,string> = {
  general:"主题、工作区风格与缓存", devices:"配对与锁屏", email:"邮箱与离线通知", voice:"提示音、服务与操作记录",
  engines:"版本与运行环境", plugins:"导入、启用与绑定", mcps:"管理工具服务", skills:"管理工作规范", secrets:"明文变量、加密密钥与文件",
  connection:"联邦节点、信令与局域网", shortcuts:"提及 Agent",
};

export function MobileSettingsIndex({select}:{select:(category:SettingsCategory)=>void}) {
  const {snapshot} = useWorkbench();
  const version = snapshot?.version ? "Base v"+snapshot.version : "Base";
  const [devices,setDevices] = useState<string>();
  const [email,setEmail] = useState<string>();
  useEffect(() => {
    const controller = new AbortController();
    const options = {signal:controller.signal};
    void request<{devices:{online:boolean}[]}>("/access/devices",options)
      .then(data=>setDevices(data.devices.filter(device=>device.online).length+" 台在线"))
      .catch(()=>{if (!controller.signal.aborted) setDevices("状态暂不可读");});
    void request<{settings:{enabled:boolean}|null}>("/email",options)
      .then(data=>setEmail(data.settings ? data.settings.enabled ? "已开启" : "已关闭" : "未配置"))
      .catch(()=>{if (!controller.signal.aborted) setEmail("状态暂不可读");});
    return ()=>controller.abort();
  },[]);
  const summary = {
    ...descriptions, devices:devices??descriptions.devices, email:email??descriptions.email,
  };
  return <div className="settings-index">
    <h1>设置</h1>
    {groups.map(group=><section className="settings-index-group" key={group.title}>
      <h2>{group.title}</h2>
      <ul>
        {group.categories.map(category=><li key={category}>
          <button type="button" onClick={()=>select(category)}>
            <strong>{settingsLabels[category]}</strong>
            <small>{summary[category]}</small>
            <WorkspaceIcon name="right"/>
          </button>
        </li>)}
      </ul>
    </section>)}
    <footer><PlatformUpdates version={version}/></footer>
  </div>;
}
