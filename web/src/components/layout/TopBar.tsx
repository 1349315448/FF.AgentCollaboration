import { openSettings } from "../../store/settingsActivity";
import { useEffect, useRef, useState } from "react";
import { TeamProposalControl } from "../dialogs/TeamProposalDialog";
import { ProjectKnowledgeDialog } from "../dialogs/ProjectKnowledgeDialog";
import { PlatformUpdates } from "./PlatformUpdates";
import { RowActions } from "./RowActions";
import { WorkspaceIcon } from "./WorkspaceIcon";
import { useWorkbench, type Topic } from "../../store/workbenchStore";
import { navigation, projectKey, remoteOnline } from "../../services/navigation";
import { knowledgeUiLocal } from "../../services/knowledge";
import { RemoteAccessStatus } from "./RemoteAccessStatus";
import { topicCounts } from "./topicCounts";

const modes = [["chat","聊天模式","chat"],["workstation","工位模式","terminal"],["tiles","多窗口","tiles"]] as const;

function shortProjectName(path?: string) {
  if (!path) return "选择项目";
  const normalized = path.replace(/[\\/]+$/, "");
  const parts = normalized.split(/[\\/]/).filter(Boolean);
  return parts.at(-1) || path;
}

export function TopBar({mobile,toggleInspector}:{mobile:boolean;toggleInspector:()=>void}) {
  const {snapshot,topic,rosters,totals,selectedTopicId,workspaceMode,workspaceSurface,switchingTopic,tilesChatHidden,inspectorOpen}=useWorkbench();
  const [projectMenuOpen, setProjectMenuOpen] = useState(false);
  const [archivedOpen, setArchivedOpen] = useState(false);
  const [settingsPath, setSettingsPath] = useState<string>();
  const pickerRef = useRef<HTMLDivElement>(null);

  useEffect(() => {
    if (!projectMenuOpen) return;
    const onPointerDown = (event: PointerEvent) => {
      if (!pickerRef.current?.contains(event.target as Node)) setProjectMenuOpen(false);
    };
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === "Escape") setProjectMenuOpen(false);
    };
    document.addEventListener("pointerdown", onPointerDown);
    document.addEventListener("keydown", onKeyDown);
    return () => {
      document.removeEventListener("pointerdown", onPointerDown);
      document.removeEventListener("keydown", onKeyDown);
    };
  }, [projectMenuOpen]);

  const counts={working:0,idle:0,offline:0};
  for (const total of totals.values()) {
    counts.working+=total.working;
    counts.idle+=total.idle;
    counts.offline+=total.offline;
  }

  const currentProject = snapshot?.project;
  const currentProjectKey = currentProject ? projectKey(currentProject) : "";
  const allTopics = snapshot?.topics ?? [];
  const projectTopics = currentProjectKey
    ? allTopics.filter(t => projectKey(t.project) === currentProjectKey)
    : [];
  const activeTopics = projectTopics.filter(t => t.status !== "finished");
  const archivedTopics = projectTopics.filter(t => t.status === "finished");
  const visibleTabs: Topic[] = topic && topic.status === "finished" && projectKey(topic.project) === currentProjectKey
    ? [...activeTopics, topic]
    : activeTopics;

  // Count unread alerts in other projects so users still notice cross-project activity
  let otherProjectsUnread = 0;
  for (const t of allTopics) {
    if (currentProjectKey && projectKey(t.project) === currentProjectKey) continue;
    otherProjectsUnread += rosters.get(t.id)?.unread ?? 0;
  }

  const version = snapshot?.version ? "Base v" + snapshot.version : "Base";

  return <>
    <header className="topbar">
      <div className="topbar-nav">
        <div className="project-switcher" ref={pickerRef}>
          <button type="button" id="project-switcher-trigger" className="ui-button ui-button--ghost ui-button--compact project-switcher-button"
            aria-haspopup="menu" aria-expanded={projectMenuOpen}
            title={currentProject ? "当前项目：" + currentProject + "（点击切换或新增项目）" : "当前项目：未选择（点击选择或新增项目）"}
            onClick={() => setProjectMenuOpen(open => !open)}>
            <span className="platform-brand-mark">
              <img src="/platform-mark.svg" width="18" height="18" alt=""/>
              <span className="connection" id="connection" role="status" title="连接中" aria-label="连接中">连接中</span>
            </span>
            <span className="project-switcher-label">当前项目</span>
            <strong className="project-switcher-name">{shortProjectName(currentProject)}</strong>
            {otherProjectsUnread > 0 && <span className="tag-inbox" title={`其他项目有 ${otherProjectsUnread} 条待处理`}>{otherProjectsUnread}</span>}
            <WorkspaceIcon name="switch"/>
          </button>

          {projectMenuOpen && <div className="project-popover" role="menu" aria-label="项目列表">
            <div className="project-popover-head">
              <span>项目</span>
              <button type="button" id="add-project" className="text-button" disabled={!snapshot}
                onClick={() => { setProjectMenuOpen(false); navigation.addProject(); }}>＋ 新增项目</button>
            </div>
            <ul className="project-popover-list">
              {(snapshot?.projects ?? []).map(path => {
                const key = projectKey(path);
                const isCurrent = !!currentProjectKey && key === currentProjectKey;
                const total = totals.get(key);
                const topicsOfProject = allTopics.filter(t => projectKey(t.project) === key);
                const topicIds = new Set(topicsOfProject.map(t => t.id));
                const remotes = snapshot?.federation?.remotes.filter(r => topicIds.has(r.topicId)) ?? [];
                const activeCount = (total ? total.agents - total.offline : 0) + remotes.filter(remoteOnline).length;
                const totalCount = (total?.agents ?? 0) + remotes.length;
                const unreadCount = topicsOfProject.reduce((sum, t) => sum + (rosters.get(t.id)?.unread ?? 0), 0);
                return <li key={key} className="project-popover-item" data-selected={isCurrent || undefined}>
                  <button type="button" className="project-popover-choice" title={path}
                    onClick={() => {
                      setProjectMenuOpen(false);
                      if (!isCurrent) void navigation.selectProject(path);
                    }}>
                    <span className="nav-dot" data-activity={total && (total.agents || remotes.length) && !activeCount ? "offline" : total?.activity}/>
                    <span className="project-popover-info">
                      <strong>{shortProjectName(path)}</strong>
                      <small>{path}</small>
                    </span>
                    {unreadCount > 0 && <span className="tag-inbox">{unreadCount}</span>}
                    <small className="project-popover-count">{activeCount}/{totalCount}</small>
                  </button>
                  <RowActions label={path + "的项目操作"}>
                    {knowledgeUiLocal && <button type="button" onClick={() => { setProjectMenuOpen(false); setSettingsPath(path); }}>项目设置</button>}
                    <button type="button" onClick={() => { setProjectMenuOpen(false); navigation.addTopic(path); }}>创建小组</button>
                    <button type="button" className="danger" onClick={() => { setProjectMenuOpen(false); navigation.removeProject(path); }}>移除项目</button>
                  </RowActions>
                </li>;
              })}
              {!(snapshot?.projects?.length) && <li className="project-popover-empty">暂无项目，点击右上角新增项目</li>}
            </ul>

            {archivedTopics.length > 0 && <div className="project-popover-archive">
              <button type="button" className="project-archive-toggle" aria-expanded={archivedOpen}
                onClick={() => setArchivedOpen(v => !v)}>
                <WorkspaceIcon name={archivedOpen ? "down" : "right"}/>
                <span>已归档小组 ({archivedTopics.length})</span>
              </button>
              {archivedOpen && <ul className="project-archive-list">
                {archivedTopics.map(t => <li key={t.id}>
                  <button type="button" className="project-archive-item" data-selected={t.id === selectedTopicId || undefined}
                    onClick={() => { setProjectMenuOpen(false); void navigation.switchTopic(t.id); }}>
                    <span className="nav-dot" data-activity={t.activity}/>
                    <span>{t.name}</span>
                  </button>
                </li>)}
              </ul>}
            </div>}
          </div>}
        </div>

        <span className="topbar-divider" aria-hidden="true"/>

        <nav className="topic-tabs" aria-label="小组切换">
          {visibleTabs.map(t => {
            const selected = t.id === selectedTopicId;
            const { online, total, unread } = topicCounts(t.id,rosters,snapshot);
            return <button key={t.id} type="button" className="topic-tab" data-topic={t.id}
              data-selected={selected || undefined} data-activity={t.activity}
              aria-current={selected ? "page" : undefined} title={t.name + (t.status === "finished" ? "（已归档）" : "")}
              onClick={() => void navigation.switchTopic(t.id)}>
              <span className="nav-dot" aria-hidden="true"/>
              <span className="topic-tab-name">{t.name}</span>
              {t.status === "finished" && <span className="topic-tab-archived">已归档</span>}
              <small className="topic-tab-count">{online}/{total}</small>
              {unread > 0 && <span className="tag-inbox" title={unread + " 条待处理"}>{unread}</span>}
            </button>;
          })}
          {currentProject && <button type="button" className="ui-button ui-button--ghost ui-button--compact topic-tab-add"
            title="新建小组" aria-label="新建小组" onClick={() => navigation.addTopic(currentProject)}>＋</button>}
        </nav>
      </div>

      <div className="topbar-right">
        {topic && <div className="workspace-switches" inert={switchingTopic}>
          <div className="workspace-surface-switch" role="group" aria-label="工作区内容">
            <button id="workspace-chat" type="button" className="ui-button ui-button--ghost ui-button--compact"
              aria-pressed={workspaceSurface!=="terminal"} onClick={()=>navigation.showWorkspaceSurface("chat")}>群聊</button>
            <button type="button" className="ui-button ui-button--ghost ui-button--compact"
              aria-pressed={workspaceSurface==="terminal" && workspaceMode!=="chat"} onClick={()=>workspaceMode==="chat"?navigation.setWorkspaceMode("workstation"):navigation.showWorkspaceSurface("terminal")}>{workspaceMode==="tiles"?"终端":"工位"}</button>
          </div>
          <div id="workspace-mode-switch" className="workspace-mode-switch" role="group" aria-label="工作区布局">
            {modes.map(([id,label,icon])=><button key={id} type="button" data-mode={id} aria-pressed={workspaceMode===id} aria-label={label} title={label}
              disabled={switchingTopic} className="ui-button ui-button--ghost ui-button--compact"
              onClick={()=>navigation.setWorkspaceMode(id)}><WorkspaceIcon name={icon}/><span>{label}</span></button>)}
          </div>
          {workspaceMode==="tiles" && <button type="button" className="ui-button ui-button--ghost ui-button--compact tiles-chat-toggle"
            aria-controls="group-chat" aria-expanded={!tilesChatHidden} onClick={()=>navigation.toggleTilesChat()}>{tilesChatHidden?"展开群聊":"收起群聊"}</button>}
        </div>}

        <div className="topbar-actions">
          <div className="agent-status-summary" role="group" aria-label="本地 Agent 状态汇总">
            {([["working","工作"],["idle","空闲"],["offline","离线"]] as const).map(([activity,label])=>
              <span key={activity} data-activity={activity} data-empty={!counts[activity]} title={label+" "+counts[activity]}>
                <span className="nav-dot" aria-hidden="true"/>{counts[activity]}
              </span>)}
          </div>
          {!mobile && <><TeamProposalControl /><RemoteAccessStatus mobile={false}/><PlatformUpdates version={version}/></>}
          <button id="open-settings"
            onKeyDown={event=>{if(event.code==="Space"||event.key===" ")event.preventDefault();}}
            onKeyUp={event=>{if(event.code==="Space"||event.key===" ")event.preventDefault();}} type="button" className="ui-button ui-button--ghost ui-button--compact" aria-haspopup="dialog"
            aria-label="设置" title="设置" onClick={()=>openSettings()}><WorkspaceIcon name="settings"/><span>设置</span></button>
          <button id="toggle-inspector" type="button" className="ui-button ui-button--ghost ui-button--compact" aria-controls="inspector-shell"
            aria-label="切换右侧文件栏" aria-pressed={inspectorOpen} aria-keyshortcuts="Control+Alt+B" title="切换右侧文件栏（Ctrl+Alt+B）"
            onClick={toggleInspector}><WorkspaceIcon name="panel"/></button>
        </div>
      </div>
    </header>
    {mobile && <RemoteAccessStatus mobile/>}
    {settingsPath && <ProjectKnowledgeDialog key={settingsPath} project={settingsPath} onClose={() => setSettingsPath(undefined)}/>}
  </>;
}
