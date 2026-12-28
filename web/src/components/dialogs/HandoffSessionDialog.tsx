import { useEffect, useRef, useState } from "react";
import { command } from "../../store/channel";
import { useWorkbench } from "../../store/workbenchStore";
import { request } from "../../services/api";
import { engineCapabilities, engineNames } from "../../services/engines";
import { toast } from "../../services/feedback";
import { WorkspaceIcon } from "../layout/WorkspaceIcon";

interface HandoffTarget {
  agentId: string;
  name: string;
  engine: string;
  online: boolean;
  hasSession: boolean;
  continuation?: string;
}

const openHandoff = command<HandoffTarget>();

const continuationLabels: Record<string, string> = {
  queued: "等待空闲后接续",
  backup: "正在备份当前会话",
  starting: "等待新会话就绪",
  handoff: "正在交付会话摘要"
};

export function HandoffSessionButton({ agentId }: { agentId: string }) {
  const { snapshot } = useWorkbench();
  const view = snapshot?.windows.find(item => item.agent.id === agentId);
  const agent = view?.agent;
  const topic = snapshot?.topics.find(item => item.id === agent?.topicId);
  if (!agent || topic?.status !== "active" || agent.dedicatedReadOnly) return null;

  return (
    <button
      type="button"
      className="text-button pane-handoff"
      onClick={() => openHandoff.request({
        agentId: agent.id,
        name: agent.name,
        engine: agent.engine,
        online: agent.online,
        hasSession: true,
        continuation: view?.continuation
      })}
    >
      <WorkspaceIcon name="switch" />
      <span>交接并创建会话</span>
    </button>
  );
}

export function HandoffSessionDialog() {
  const dialog = useRef<HTMLDialogElement>(null);
  const [target, setTarget] = useState<HandoffTarget>();
  const [autoSupported, setAutoSupported] = useState(true);
  const [manualOpen, setManualOpen] = useState(false);
  const [note, setNote] = useState("");
  const [title, setTitle] = useState("");
  const [summary, setSummary] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");

  const { snapshot } = useWorkbench();
  const liveView = target ? snapshot?.windows.find(item => item.agent.id === target.agentId) : undefined;
  const online = liveView ? liveView.agent.online : (target?.online ?? false);
  const continuation = liveView?.continuation ?? target?.continuation;
  const continuationWait = liveView?.continuationWait;

  useEffect(() => {
    return openHandoff.bind(detail => {
      if (!dialog.current || dialog.current.open) return false;
      setTarget(detail);
      setNote("");
      setTitle("");
      setSummary("");
      setManualOpen(false);
      setError("");
      setAutoSupported(true);
      void engineCapabilities().then(map => {
        const cap = map[detail.engine];
        if (cap && cap.supportsAutoContinuation === false) setAutoSupported(false);
      }).catch(() => { /* Keep default copy if capability lookup fails temporarily. */ });
      return true;
    });
  }, []);

  useEffect(() => {
    if (target && !dialog.current?.open) dialog.current?.showModal();
  }, [target]);

  const useManual = autoSupported && manualOpen;
  const blockedByContinuation = Boolean(continuation);
  const cannotSubmit = busy || blockedByContinuation || (useManual ? !summary.trim() : !online);

  async function runContinuationAction(action: "start" | "cancel") {
    if (!target || busy) return;
    setBusy(true);
    setError("");
    try {
      await request(action === "start" ? `/windows/${target.agentId}/continuation/start` : `/windows/${target.agentId}/continuation`,
        { method: action === "start" ? "POST" : "DELETE" });
      dialog.current?.close();
      toast(action === "start" ? `已为 @${target.name} 开始接续新会话` : `已取消 @${target.name} 的会话接续`, "success");
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : "操作失败");
    } finally {
      setBusy(false);
    }
  }

  async function submit(event: React.FormEvent) {
    event.preventDefault();
    if (!target || cannotSubmit) return;
    setBusy(true);
    setError("");
    try {
      const body = useManual
        ? { title: title.trim() || undefined, summary: summary.trim() }
        : { note: note.trim() || undefined };
      const result = await request<{ mode: "auto" | "manual" | "prompt" }>(`/windows/${target.agentId}/handoff`, {
        method: "POST",
        body
      });
      dialog.current?.close();
      if (result.mode === "manual") toast(`已为 @${target.name} 安排交接新建会话`, "success");
      else if (result.mode === "auto") toast(`已通知 @${target.name} 整理交接并命名新会话`, "success");
      else toast(`已通知 @${target.name} 整理交接文档与命名建议`, "success");
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : "发起交接失败");
    } finally {
      setBusy(false);
    }
  }

  return (
    <dialog
      ref={dialog}
      id="handoff-session-dialog"
      className="ui-dialog ui-dialog--medium"
      {...({ closedby: "any" } as Record<string, string>)}
      aria-labelledby="handoff-session-title"
      onClose={event => {
        event.currentTarget.returnValue = "";
        setTarget(undefined);
      }}
      onCancel={event => { if (busy) event.preventDefault(); }}
    >
      <form onSubmit={event => void submit(event)}>
        <header className="dialog-header">
          <div>
            <h2 id="handoff-session-title">交接并创建会话</h2>
            {target && <small className="handoff-context">@{target.name} · {engineNames[target.engine] ?? target.engine}</small>}
          </div>
          <button type="button" className="icon-button" disabled={busy} aria-label="关闭交接弹窗" onClick={() => dialog.current?.close()}>×</button>
        </header>
        <div className="dialog-body">
          {blockedByContinuation && (
            <div className="handoff-notice" role="status">
              <p>
                当前会话正在交接中：{continuation === "queued" && continuationWait
                  ? `等待接续（${continuationWait}）`
                  : (continuationLabels[continuation!] ?? continuation)}。
              </p>
              <div className="handoff-continuation-actions">
                {continuation === "queued" && (
                  <button type="button" className="button primary" disabled={busy || !online}
                    onClick={() => void runContinuationAction("start")}>立即接续</button>
                )}
                {(continuation === "queued" || continuation === "starting" || continuation === "handoff") && (
                  <button type="button" className="button" disabled={busy}
                    onClick={() => void runContinuationAction("cancel")}>取消接续</button>
                )}
              </div>
            </div>
          )}
          {!useManual && (
            <>
              <p className="handoff-desc">
                {autoSupported
                  ? "通知当前 Agent 整理交接文档、自己为新会话命名（末尾带 -使用中）并调用接续工具。空闲后平台将自动开启新会话、投递交接文档，并将原会话标题改为 -已归档 后归档。"
                  : "当前引擎暂不支持平台预分配新会话编号。点击后会通知 Agent 写入个人知识库交接记录、给出带 -使用中 的新会话标题建议，并在具备原生接口时将原会话标记为 -已归档。"}
              </p>
              {!online && !blockedByContinuation && (
                <p className="form-error" role="status">终端当前离线，请先启动 Agent 再发起自动交接{autoSupported ? "，或展开下方手动填写摘要。" : "。"}</p>
              )}
              <label className="field">
                补充交接重点（选填）
                <textarea
                  rows={3}
                  maxLength={2000}
                  autoFocus
                  disabled={busy || blockedByContinuation}
                  placeholder="例如：保留未提交的前端改动，下一会话优先完成回归验收"
                  value={note}
                  onChange={event => setNote(event.target.value)}
                />
              </label>
            </>
          )}
          {autoSupported && !blockedByContinuation && (
            <details
              className="handoff-manual-toggle"
              open={manualOpen}
              onToggle={event => setManualOpen(event.currentTarget.open)}
            >
              <summary>旧会话卡死？手动填写摘要直接交接</summary>
              <div className="handoff-manual-fields">
                <label className="field">
                  新会话标题（选填，自动补 -使用中）
                  <input
                    maxLength={120}
                    disabled={busy}
                    placeholder="留空则按 小组-Agent-序号-使用中 自动生成"
                    value={title}
                    onChange={event => setTitle(event.target.value)}
                  />
                </label>
                <label className="field">
                  交接摘要
                  <textarea
                    rows={4}
                    maxLength={12000}
                    disabled={busy}
                    required={useManual}
                    placeholder="填写目标、已完成进展、未提交改动和下一步待办…"
                    value={summary}
                    onChange={event => setSummary(event.target.value)}
                  />
                </label>
              </div>
            </details>
          )}
          {error && <p className="form-error" role="alert">{error}</p>}
        </div>
        <footer className="dialog-footer">
          <button type="button" className="button" disabled={busy} onClick={() => dialog.current?.close()}>取消</button>
          <button type="submit" className="button primary" disabled={cannotSubmit}>
            {busy ? "正在提交…" : useManual ? "直接交接并新建" : "通知 Agent 交接"}
          </button>
        </footer>
      </form>
    </dialog>
  );
}
