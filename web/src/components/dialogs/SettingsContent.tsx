import { useSyncExternalStore } from "react";
import { NodePreferences } from "../federation/Federation";
import { SignalingPreferences } from "../federation/SignalingPreferences";
import { LanAccessSettings } from "./LanAccessSettings";
import { EmailReminderSettings } from "./EmailReminderSettings";
import { IdleSleepSettings } from "./IdleSleepSettings";
import { RemoteDeviceSettings } from "./RemoteDeviceSettings";
import { fullControlWorkbench } from "../../services/workbenchPage";
import { ResourceManager } from "./ResourceManager";
import { SecretSettings } from "./SecretSettings";
import { PluginSettings } from "./PluginSettings";
import { setThemePreference, subscribeTheme, themePreference, type ThemePreference } from "../../services/theme";
import { setOfficeStylePreference, useOfficeStyle, type OfficeStyle } from "../../services/officeStyle";

import type { SettingsCategory } from "./MobileSettings";

export function SettingsContent({category,active}:{category:SettingsCategory|null;active:boolean}) {
  const theme = useSyncExternalStore(subscribeTheme, themePreference);
  const officeStyle = useOfficeStyle();
  return (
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
      {fullControlWorkbench && active && category==="general" && <IdleSleepSettings/>}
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
      <NodePreferences active={active} />
      {fullControlWorkbench && <SignalingPreferences active={active}/>}
      {fullControlWorkbench && <LanAccessSettings active={active}/>}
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
    <div id="settings-section-plugins" hidden={category!=="plugins"}>
      {category==="plugins" && active && <PluginSettings/>}
    </div>
    <div id="settings-section-secrets" hidden={category!=="secrets"}>
      {category==="secrets" && active && <SecretSettings/>}
    </div>
    <section id="settings-section-shortcuts" hidden={category!=="shortcuts"}><h3>快捷键</h3>
    <div className="mention-setting"><label htmlFor="mention-record">提及 Agent</label>
      <button type="button" id="mention-record" className="button" title="点击后按下新的组合键">Alt+Shift+A</button>
      <button type="button" id="mention-save" className="button" disabled>保存</button>
      <button type="button" id="mention-reset" className="text-button">恢复默认</button></div>
    <small id="mention-key-feedback" role="status"></small>
    </section>
  </div>
  );
}
