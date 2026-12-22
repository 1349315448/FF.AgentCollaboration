import { TerminalPowerButton } from "./TerminalPowerButton";
import { usePane, usePaneView } from "./panePresentation";
import { PlatformRichView } from "./PlatformRichView";
import { useWorkbench } from "../../store/workbenchStore";

export function TerminalMount({revealId}:{revealId?:number}) {
  const pane = usePane();
  const conversation=usePaneView()?.conversation;
  const view = useWorkbench().snapshot?.windows.find(item => item.agent.id === pane?.id);
  const starting = pane?.powerAction === "start";
  const waking = view?.activity === "waking";
  const booting = !!pane?.online && !starting && (waking || view?.activity === "starting");
  return <div className="terminal-surface" data-conversation={conversation||undefined} tabIndex={-1} role="region" aria-label="终端历史">
    <div className="terminal-viewport" aria-hidden={conversation||undefined} inert={conversation||undefined} aria-label={pane && pane.name + " 原生终端"} />
    {pane?.platform?.terminal && <PlatformRichView key={pane.platform.terminal} id={pane.id} project={pane.project}
      active={!!conversation} booting={booting} revealId={revealId} />}
    {booting && <div className="terminal-booting" role="status" aria-live="polite">
      <span className="terminal-booting-pill">
        <span className="platform-status-spin terminal-booting-spin" aria-hidden="true" />
        <span>{waking ? "正在唤醒…" : conversation ? "开机中，正在加载会话…" : "开机中，正在加载终端…"}</span>
      </span>
    </div>}
    <div className="terminal-paging" hidden={!pane?.online || conversation} role="group" aria-label="终端历史翻页">
      <button type="button" className="reading-toggle" aria-pressed="false" title="F6 切换阅读与输入">阅读</button>
      <button type="button" data-page="-1" aria-label="向上翻页" title="向上翻页">↑</button>
      <button type="button" data-page="1" aria-label="向下翻页" title="向下翻页">↓</button>
    </div>
    <div className="terminal-overlay" hidden={!pane || (pane.online && !starting)}>
      <strong className="offline-name">@{pane?.name}</strong>
      <div className="terminal-launch">
        <TerminalPowerButton launcher />
        <small className="exit-status" role="status" hidden={!starting && !pane?.exitText}>{starting ? "正在启动…" : pane?.exitText}</small>
      </div>
    </div>
  </div>;
}
