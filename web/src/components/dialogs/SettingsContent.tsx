import { StorageCleanupSettings } from "./StorageCleanupSettings";
import { FailedTurnRetrySettings } from "./FailedTurnRetrySettings";
import { IdleSleepSettings } from "./IdleSleepSettings";
import { useEffect, useState, lazy, Suspense, useSyncExternalStore } from "react";
import { PanelLoading } from "../common/PanelLoading";
import { NodePreferences } from "../federation/Federation";
import { fullControlWorkbench } from "../../services/workbenchPage";
import { setThemePreference, subscribeTheme, themePreference, type ThemePreference } from "../../services/theme";
import { setOfficeStylePreference, useOfficeStyle, type OfficeStyle } from "../../services/officeStyle";
import type { SettingsCategory } from "./MobileSettings";

const SignalingPreferences = lazy(() => import("../federation/SignalingPreferences").then(m => ({ default: m.SignalingPreferences })));
const LanAccessSettings = lazy(() => import("./LanAccessSettings").then(m => ({ default: m.LanAccessSettings })));
const VoiceSettings = lazy(() => import("./VoiceSettings").then(m => ({ default: m.VoiceSettings })));
const EmailReminderSettings = lazy(() => import("./EmailReminderSettings").then(m => ({ default: m.EmailReminderSettings })));
const RemoteDeviceSettings = lazy(() => import("./RemoteDeviceSettings").then(m => ({ default: m.RemoteDeviceSettings })));
const ResourceManager = lazy(() => import("./ResourceManager").then(m => ({ default: m.ResourceManager })));
const SecretSettings = lazy(() => import("./SecretSettings").then(m => ({ default: m.SecretSettings })));
const PluginSettings = lazy(() => import("./PluginSettings").then(m => ({ default: m.PluginSettings })));

export function SettingsContent({category,active}:{category:SettingsCategory|null;active:boolean}) {
  const theme = useSyncExternalStore(subscribeTheme, themePreference);
  // Keep only the general preferences while this drawer is open. Never cache secrets.
  const [visited,setVisited]=useState(false);
  const general=active && (category==="general" || visited);
  useEffect(()=>{
    if (!active) setVisited(false);
    else if(category==="general") setVisited(true);
  },[active,category]);
  const officeStyle = useOfficeStyle();
  return (
  <div className="settings-scroll" data-resource={category==="mcps"||category==="skills"}>
    <Suspense fallback={<PanelLoading/>}>
    <div id="settings-section-general" hidden={category!=="general"}>
      <span className="general-progress" role="status">正在加载…</span>
      <section className="ui-section">
        <h3>外观</h3>
        <label className="ui-row" htmlFor="theme-preference">主题模式
          <select className="ui-select" id="theme-preference" value={theme} onChange={event=>setThemePreference(event.target.value as ThemePreference)}>
            <option value="system">跟随系统</option>
            <option value="dark">暗色 · 星穹青墨</option>
            <option value="light">浅色 · 晴空素瓷</option>
          </select>
        </label>
        <label className="ui-row" htmlFor="office-style-preference">工作区风格
          <select className="ui-select" id="office-style-preference" value={officeStyle} onChange={event=>setOfficeStylePreference(event.target.value as OfficeStyle)}>
            <option value="chibi">Q版工作区 · 2D 办公室</option>
            <option value="minimal">简约工作区 · 纯 SVG 等轴工位</option>
          </select>
        </label>
      </section>
      {fullControlWorkbench && general && <><IdleSleepSettings/><FailedTurnRetrySettings/></>}
      <section className="ui-section">
        <div className="ui-row">
          <h3>数据存储与交接目录</h3>
          <button type="button" className="ui-button ui-button--secondary" id="save-paths">保存目录配置</button>
        </div>
        <div id="settings-paths"></div>
        <p id="settings-database"></p>
      </section>
      {general && <StorageCleanupSettings/>}
    </div>
    <div id="settings-section-connection" hidden={category!=="connection"}>
      <NodePreferences active={active&&category==="connection"} />
      {fullControlWorkbench && active && category==="connection" && <SignalingPreferences active={active}/>}
      {fullControlWorkbench && active && category==="connection" && <LanAccessSettings active={active}/>}
    </div>
    <div id="settings-section-voice" hidden={category!=="voice"}>
      {active && category==="voice" && <VoiceSettings />}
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
    </Suspense>
  </div>
  );
}
