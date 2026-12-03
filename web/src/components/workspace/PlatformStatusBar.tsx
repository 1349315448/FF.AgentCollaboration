import { useRef, useState } from "react";
import { request } from "../../services/api";
import { toast } from "../../services/feedback";
import { refresh } from "../../runtime/workbench.js";
import { usePane } from "./panePresentation";
import { useWorkDuration } from "./workDuration";

function tokens(value: number) {
  return value < 1000 ? String(value) : (value / 1000).toFixed(1).replace(/\.0$/, "") + "k";
}

export function PlatformStatusBar() {
  const pane = usePane();
  const platform = pane?.platform;
  const duration = useWorkDuration(platform && pane?.workingMs, platform && pane?.workingSince);
  const busy=useRef(false);
  const [pending,setPending]=useState("");
  if (!pane || !platform) return null;
  const { activity, status, effort, approval } = platform;
  const running = activity === "working";
  const recovery=status?.phase==="stalled" || status?.phase==="disconnected" || status?.phase==="reconnecting";
  const reconnecting=status?.phase==="reconnecting";
  const phase = running || recovery ? status?.phase : null;
  const action = phase === "thinking" ? "思考中" : phase === "tool" ? `工具调用中 (${status?.toolCount})` : running ? phase === "working" ? "正在处理" : "等待模型响应…"
    : activity === "waiting" ? "等待审批" : activity === "reading" ? "查看中" : activity === "starting" ? "开机中" : "待命";
  const description = recovery ? status?.detail ?? action : [action,running && status?.detail].filter(Boolean).join(" · ");
  const percent=status && status.size>0 ? `${(status.used/status.size*100).toFixed(1)}%` : null;
  const usage=percent && status ? `上下文 ${tokens(status.used)}/${tokens(status.size)} · ${percent}` : null;
  const configuration=[pane.model,effort,approval==="auto"?"自动审批":"询问审批"].filter(Boolean).join(" · ");
  async function control(action:string) {
    if (busy.current || !pane || !platform?.terminal) return;
    busy.current=true;
    setPending(action);
    try { await request(`/windows/${pane.id}/platform-control`,{method:"POST",body:{terminal:platform.terminal,action}}); }
    catch (err) { toast(err instanceof Error?err.message:"终端操作失败","error"); }
    finally { await refresh(); busy.current=false; setPending(""); }
  }
  return <div className="platform-status-bar" aria-label="平台终端状态" data-phase={phase ?? activity}>
    <span className="platform-status-action" title={description}>
      {(running && !recovery || reconnecting) && <span className="platform-status-spin" aria-hidden="true"/>}
      <span>{description}</span>
    </span>
    {recovery ? <div className="platform-controls">
      <button type="button" className="text-button save-progress" aria-busy={pending==="reconnect" || undefined}
        disabled={!!pending || reconnecting} onClick={()=>void control("reconnect")}>{pending==="reconnect"?"重连中…":"重连会话"}</button>
      {phase==="stalled" && <button type="button" className="text-button save-progress" aria-busy={pending==="interrupt" || undefined}
        disabled={!!pending} onClick={()=>void control("interrupt")}>{pending==="interrupt"?"中断中…":"中断"}</button>}
    </div> : <div className="platform-status-meta" title={[configuration,usage].filter(Boolean).join(" · ")}>
      <span className="platform-status-config">{configuration}</span>
      {percent && <span className="platform-status-usage" title={usage ?? undefined}>{percent}</span>}
      {duration && <time className="platform-status-time" title={duration.paused ? "审批期间暂停计时" : "本轮耗时"}>{duration.text}</time>}
    </div>}
  </div>;
}
