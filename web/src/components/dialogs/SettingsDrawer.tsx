import { useEffect, useState, useSyncExternalStore } from "react";
import { NodePreferences } from "../federation/Federation";
import { SignalingPreferences } from "../federation/SignalingPreferences";
import { LanAccessSettings } from "./LanAccessSettings";
import { EmailReminderSettings } from "./EmailReminderSettings";
import { RemoteDeviceSettings } from "./RemoteDeviceSettings";
import { fullControlWorkbench } from "../../services/workbenchPage";
import { ResourceManager } from "./ResourceManager";
import { setThemePreference, subscribeTheme, themePreference, type ThemePreference } from "../../services/theme";
import { setOfficeStylePreference, useOfficeStyle, type OfficeStyle } from "../../services/officeStyle";

const categories = [
  ["general","常规"],["connection","协作连接"],["devices","远程与设备"],["email","邮件提醒"],["engines","CLI 引擎"],
  ["mcps","MCP 管理"],["skills","Skills 管理"],["shortcuts","快捷键"]
] as const;

export function SettingsDrawer() {
  const [category,select] = useState<(typeof categories)[number][0]>("general");
  const theme = useSyncExternalStore(subscribeTheme, themePreference);
  const officeStyle = useOfficeStyle();
  useEffect(()=>{
    const show=(event:Event)=>{if((event as CustomEvent).detail==="devices")select("devices");};
    window.addEventListener("ff:open-settings",show);
    return ()=>window.removeEventListener("ff:open-settings",show);
  },[]);
  return (
    <dialog id="settings-dialog" className="ui-dialog ui-dialog--large" closedby="any" aria-labelledby="settings-title" onClose={()=>select("general")}>
      <header className="dialog-header"><h2 id="settings-title">工作台设置</h2><button type="button" className="icon-button" id="close-settings" aria-label="关闭配置">×</button></header>
      <div className="settings-layout">
        <nav className="settings-nav" aria-label="设置分类">
          {categories.map(([id,label])=><button key={id} id={"settings-category-"+id} type="button" className="ui-button ui-button--ghost"
            aria-pressed={category===id} aria-controls={"settings-section-"+id} onClick={()=>select(id)}>{label}</button>)}
        </nav>
        <div className="settings-scroll" data-resource={category==="mcps"||category==="skills"}>
          <div id="settings-section-general" hidden={category!=="general"}>
            <section>
              <h3>外观</h3>
              <label className="ui-field theme-field" htmlFor="theme-preference">主题模式
                <select id="theme-preference" value={theme} onChange={event=>setThemePreference(event.target.value as ThemePreference)}>
                  <option value="system">跟随系统</option>
                  <option value="dark">暗色 · 星穹青墨</option>
                  <option value="light">浅色 · 晴空素瓷</option>
                </select>
              </label>
              <label className="ui-field theme-field" htmlFor="office-style-preference">工作区风格
                <select id="office-style-preference" value={officeStyle} onChange={event=>setOfficeStylePreference(event.target.value as OfficeStyle)}>
                  <option value="chibi">Q版工作区 · 2D 办公室</option>
                  <option value="minimal">简约工作区 · 纯 SVG 等轴工位</option>
                </select>
              </label>
            </section>
            <section><h3>数据存储与交接目录</h3><div id="settings-paths"></div><p id="settings-database"></p>
              <button type="button" className="button primary" id="save-paths">保存目录配置</button>
            </section>
            <section><h3>协作日志清理</h3>
              <small id="log-count"></small>
              <div id="log-cleanup">
                <button className="button" type="button" data-days="30">清理 30 天前</button>
                <button className="button" type="button" data-days="15">清理 15 天前</button>
                <button className="button" type="button" data-days="7">清理 7 天前</button>
                <button className="ui-button ui-button--danger" type="button" data-days="0">全部清理</button>
              </div>
              <small id="cleanup-result" role="status"></small>
            </section>
          </div>
          <div id="settings-section-connection" hidden={category!=="connection"}>
            <NodePreferences />
            {fullControlWorkbench && <SignalingPreferences/>}
            {fullControlWorkbench && <LanAccessSettings/>}
          </div>
          <div id="settings-section-email" hidden={category!=="email"}>
            {category==="email" && <EmailReminderSettings />}
          </div>
          <div id="settings-section-devices" hidden={category!=="devices"}>
            {category==="devices" && <RemoteDeviceSettings/>}
          </div>
          <div id="settings-section-engines" hidden={category!=="engines"}>
            <section><h3>CLI 引擎</h3><div id="settings-engines"></div></section>
            <section><h3>运行环境</h3><div id="settings-environment"></div></section>
          </div>
          <div id="settings-section-mcps" className="settings-resource" hidden={category!=="mcps"}>
            {category==="mcps"&&<ResourceManager kind="MCP"/>}
          </div>
          <div id="settings-section-skills" className="settings-resource" hidden={category!=="skills"}>
            {category==="skills"&&<ResourceManager kind="Skills"/>}
          </div>
          <section id="settings-section-shortcuts" hidden={category!=="shortcuts"}><h3>快捷键</h3>
          <div className="mention-setting"><label htmlFor="mention-record">提及 Agent</label>
            <button type="button" id="mention-record" className="button" title="点击后按下新的组合键">Alt+Shift+A</button>
            <button type="button" id="mention-save" className="button" disabled>保存</button>
            <button type="button" id="mention-reset" className="text-button">恢复默认</button></div>
          <small id="mention-key-feedback" role="status"></small>
          </section>
        </div>
      </div>
      <small id="settings-feedback" role="status"></small>
    </dialog>
  );
}
