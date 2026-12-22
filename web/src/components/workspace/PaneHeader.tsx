import { TerminalPowerButton } from "./TerminalPowerButton";
import { usePane, usePaneView } from "./panePresentation";
import { LeaderFlag } from "../layout/LeaderFlag";
import { PaneActions } from "./PaneActions";
import { useWorkDuration } from "./workDuration";
import { engineLogoSvg } from "../../services/engineLogos";
import { useEngineQuota } from "../../services/engineQuota";

export function PaneHeader() {
  const pane = usePane();
  const view = usePaneView();
  const quota = useEngineQuota(pane?.engineId ?? "", pane?.project, pane?.quotaModel);
  const duration = useWorkDuration(pane?.workingMs, pane?.workingSince);
  const engine = pane?.engine === "GitHub Copilot" ? "Copilot" : pane?.engine;
  const logo = engineLogoSvg(pane?.engineId);
  const engineModel = [engine, pane?.model].filter(Boolean).join(" / ");
  const statusTitle = [pane?.statusDetail,pane?.badge?.detail,
    duration && (duration.paused ? "已工作（等待审批暂停）" : "已工作") + " " + duration.text].filter(Boolean).join(" · ");

  return (
    <header className="pane-header" data-supervision={pane?.supervision}>
      <div className="pane-title-group">
        <button className="text-button toggle-collapse" type="button" aria-expanded="true" title="缩小到顶部">⤡ 缩小</button>
        <TerminalPowerButton />
        {logo ? <span className="engine-mini-badge engine-mini-badge--sm" aria-hidden="true">
          <span className="engine-mini-logo" dangerouslySetInnerHTML={{__html:logo}}/>
          <span className="nav-dot agent-light"></span>
        </span> : <span className="nav-dot agent-light" aria-hidden="true"></span>}
        <span className="pane-name">
          <button type="button" className="tile-name agent-name terminal-title" title={pane?.name}>{pane && "@" + pane.name}</button>
          {pane?.isLeader && <LeaderFlag />}
        </span>
        {view && <div className="platform-view-switch" role="group" aria-label="平台终端视图">
          <button className="text-button" type="button" aria-pressed={view.conversation} onClick={view.showConversation}>对话</button>
          <button className="text-button" type="button" aria-pressed={!view.conversation} onClick={view.showTerminal}>终端</button>
        </div>}
      </div>
      <span className="tile-engine" title={pane?.modelTitle ?? engineModel}>{engineModel}</span>
      <span className="terminal-status status-label" title={statusTitle}>
        {pane?.status}
        {pane?.badge && <span data-badge={pane.badge.tone}> · {pane.badge.label}</span>}
        {duration && !pane?.platform && <span className="work-duration" data-long={duration.long || undefined} data-paused={duration.paused || undefined}> · {duration.text}</span>}
      </span>
      <button className="text-button pane-quota" type="button" title={quota?.title} disabled={quota?.loading}
        aria-label={quota ? quota.value + "，点击刷新额度" : "查看并刷新剩余额度"}>
        <span className="quota-value">{quota?.value ?? "额度"}</span>
      </button>
      <button className="text-button terminal-fallback" hidden type="button">已用原生终端 · 设置</button>
      <PaneActions id={pane?.id}>
        <small className="approval-current" title="此处显示工作台的启动设置。在 CLI 内修改后，以原生终端为准。">当前模式：引擎默认</small>
        <small className="mcp-restart" hidden title="MCP 配置已更新，重启终端生效">MCP 待重启</small>
      </PaneActions>
    </header>
  );
}
