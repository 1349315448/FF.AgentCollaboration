import { TerminalPowerButton } from "./TerminalPowerButton";
import { usePane } from "./panePresentation";
import { LeaderFlag } from "../layout/LeaderFlag";
import { PaneActions } from "./PaneActions";

export function PaneHeader() {
  const pane = usePane();
  const engine = pane?.engine === "GitHub Copilot" ? "Copilot" : pane?.engine;
  const engineModel = [engine, pane?.model].filter(Boolean).join(" / ");

  return (
    <header className="pane-header" data-supervision={pane?.supervision}>
      <div className="pane-title-group">
        <button className="text-button toggle-collapse" type="button" aria-expanded="true" title="缩小到顶部">⤡ 缩小</button>
        <TerminalPowerButton />
        <span className="nav-dot agent-light" aria-hidden="true"></span>
        <span className="pane-name">
          <button type="button" className="tile-name agent-name terminal-title" title={pane?.name}>{pane && "@" + pane.name}</button>
          {pane?.isLeader && <LeaderFlag />}
        </span>
      </div>
      <span className="tile-engine" title={engineModel}>{engineModel}</span>
      <span className="terminal-status status-label" title={pane?.statusDetail}>{pane?.status}</span>
      <button className="text-button pane-quota" type="button" aria-label="查看并刷新剩余额度"><span className="quota-value">额度</span><small className="quota-reset" hidden></small></button>
      <PaneActions id={pane?.id}>
        <small className="approval-current" title="此处显示工作台的启动设置。在 CLI 内修改后，以原生终端为准。">当前模式：引擎默认</small>
        <small className="mcp-restart" hidden title="MCP 配置已更新，重启终端生效">MCP 待重启</small>
      </PaneActions>
    </header>
  );
}
