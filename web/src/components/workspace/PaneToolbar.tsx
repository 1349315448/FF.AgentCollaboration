import { useState } from "react";
import { request } from "../../services/api";
import { toast } from "../../services/feedback";
import { usePane } from "./panePresentation";

const continuationLabels:Record<string,string>={queued:"等待空闲后接续",backup:"正在备份当前会话",
  starting:"等待新会话就绪",handoff:"正在交付会话摘要"};

export function PaneToolbar() {
  const pane=usePane();
  const online=pane?.online;
  const [busy,setBusy]=useState(false);
  const continuation=pane?.continuation;
  const label=continuation
    ? (continuation==="queued" && pane?.continuationWait
        ? `等待接续：${pane.continuationWait}`
        : continuationLabels[continuation] ?? continuation)
    : undefined;

  async function runContinuationAction(action:"start"|"cancel") {
    if (!pane || busy) return;
    setBusy(true);
    try {
      await request(action==="start" ? `/windows/${pane.id}/continuation/start` : `/windows/${pane.id}/continuation`,
        {method:action==="start" ? "POST" : "DELETE"});
      toast(action==="start" ? "已开始接续新会话" : "已取消会话接续", "success");
    } catch (error) {
      toast(error instanceof Error ? error.message : "操作失败", "error");
    } finally {
      setBusy(false);
    }
  }

  return (
    <footer className="terminal-toolbar">
      <div className="terminal-actions" role="group" aria-label="终端操作">
        <button className="text-button insert-file" disabled={!online} type="button" aria-label="选择文件" title="插入文件（Alt+Shift+F）"><span className="folder-icon" aria-hidden="true"></span><span className="action-label">文件</span></button>
        <button className="text-button shortcuts-toggle" disabled={!online} type="button" aria-label="快捷指令" title="快捷指令">指令 ▾</button>
        <div className="shortcut-menu" popover="auto" aria-label="快捷指令"></div>
        <div className="pane-preferences" role="group" aria-label="审批与收件">
          <button className="text-button pane-approval" type="button" aria-label="切换审批" title="配置当前 Agent 的审批权限">切换审批</button>
          <div className="receive-controls">
            <label className="auto-receive"><input type="checkbox" role="switch" />自动接收</label>
            <select className="receive-mode" aria-label="收件方式">
              <option value="queued">安全追加 / 排队</option>
              <option value="immediate">允许强制打断</option>
            </select>
          </div>
        </div>
        {continuation&&<span className="continuation-status" role="status" title={label}>
          <small className="continuation-text">{label}</small>
          {continuation==="queued"&&<button className="text-button continuation-action" type="button" disabled={busy||!online}
            onClick={()=>void runContinuationAction("start")}>立即接续</button>}
          {(continuation==="queued"||continuation==="starting"||continuation==="handoff")&&<button className="text-button continuation-action" type="button" disabled={busy}
            onClick={()=>void runContinuationAction("cancel")}>取消</button>}
        </span>}
        <button className="text-button pane-more" type="button" aria-label="更多终端操作">更多 ▾</button>
        <div className="pane-more-menu" popover="auto" aria-label="更多终端操作">
          <button className="text-button pane-delivery-status" type="button">投递诊断</button>
        </div>
      </div>
    </footer>
  );
}
