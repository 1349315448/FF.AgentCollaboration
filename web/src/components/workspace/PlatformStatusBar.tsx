import { usesCodexPolicy, codexChoices, codexChoice } from "../../services/approvalChoices";
import { DshUsage } from "./DshUsage";
import { Fragment, useEffect, useRef, useState } from "react";
import { request } from "../../services/api";
import { toast } from "../../services/feedback";
import { refresh } from "../../runtime/workbench.js";
import { usePane } from "./panePresentation";

interface OptionChoice { value: string; name: string; group?: string | null }
interface PlatformOptions {
  currentModel?: string | null;
  models: OptionChoice[];
  currentEffort?: string | null;
  efforts: OptionChoice[];
  approval: "auto" | "ask" | "never";
}
type MenuKind = "model" | "effort" | "approval" | null;

function tokens(value: number) {
  return value < 1000 ? String(value) : (value / 1000).toFixed(1).replace(/\.0$/, "") + "k";
}

export function PlatformStatusBar() {
  const pane = usePane();
  const platform = pane?.platform;
  const barRef = useRef<HTMLDivElement>(null);
  const busy = useRef(false);
  const [pending, setPending] = useState("");
  const [openMenu, setOpenMenu] = useState<MenuKind>(null);
  const [options, setOptions] = useState<PlatformOptions | null>(null);
  const [loadingOptions, setLoadingOptions] = useState(false);
  const [optionsError, setOptionsError] = useState("");

  useEffect(() => { setOpenMenu(null); setOptions(null); setOptionsError(""); }, [pane?.id, platform?.terminal]);

  useEffect(() => {
    if (!openMenu) return;
    const onPointer = (event: PointerEvent) => {
      if (barRef.current && !barRef.current.contains(event.target as Node)) setOpenMenu(null);
    };
    const onKey = (event: KeyboardEvent) => {
      if (event.key === "Escape") { event.stopPropagation(); setOpenMenu(null); }
    };
    document.addEventListener("pointerdown", onPointer);
    document.addEventListener("keydown", onKey);
    return () => {
      document.removeEventListener("pointerdown", onPointer);
      document.removeEventListener("keydown", onKey);
    };
  }, [openMenu]);

  if (!pane || !platform) return null;
  const { activity, status, effort, approval } = platform;
  const running = activity === "working";
  const locked = running || activity === "waiting" || activity === "starting" || !!pending;
  const recovery = status?.phase === "stalled" || status?.phase === "disconnected" || status?.phase === "reconnecting";
  const reconnecting = status?.phase === "reconnecting";
  const phase = running || recovery ? status?.phase : null;
  const action = phase === "thinking" ? "思考中" : phase === "tool" ? `工具调用中 (${status?.toolCount})` : running ? phase === "working" ? "正在处理" : "等待模型响应…"
    : activity === "waiting" ? "等待审批" : activity === "reading" ? "查看中" : activity === "starting" ? "开机中"
      : pane.backgroundWorking ? pane.status : "待命";
  const description = recovery ? status?.detail ?? action : [action, running && status?.detail].filter(Boolean).join(" · ");
  const percent = status && status.size > 0 ? `${(status.used / status.size * 100).toFixed(1)}%` : null;
  const usage = percent && status ? `上下文 ${tokens(status.used)}/${tokens(status.size)} · ${percent}` : null;
  const selectedPolicy = usesCodexPolicy(pane.engineId) ? codexChoice(approval) : null;
  const approvalLabel = selectedPolicy ? selectedPolicy[1] : approval === "auto" ? "自动审批" : "询问审批";
  const configuration = [pane.model, effort, approvalLabel].filter(Boolean).join(" · ");
  const lockHint = running || activity === "waiting" ? "等待本轮结束后可切换" : activity === "starting" ? "开机完成后可切换" : undefined;

  async function control(actionName: string, payload?: Record<string, unknown>, successText?: string) {
    if (busy.current || !pane || !platform?.terminal) return;
    busy.current = true;
    setPending(actionName);
    setOpenMenu(null);
    try {
      await request(`/windows/${pane.id}/platform-control`, { method: "POST", body: { terminal: platform.terminal, action: actionName, ...payload } });
      if (successText) toast(successText, "success");
    } catch (err) {
      toast(err instanceof Error ? err.message : "终端操作失败", "error");
    } finally {
      await refresh();
      if (actionName === "options" || actionName === "approval") {
        request<PlatformOptions>(`/windows/${pane.id}/platform-options`).then(setOptions).catch(() => {});
      }
      busy.current = false;
      setPending("");
    }
  }

  async function toggleMenu(kind: Exclude<MenuKind, null>) {
    if (locked || !pane) return;
    if (openMenu === kind) { setOpenMenu(null); return; }
    setOpenMenu(kind);
    if (kind === "approval") return;
    setLoadingOptions(true);
    setOptionsError("");
    try {
      setOptions(await request<PlatformOptions>(`/windows/${pane.id}/platform-options`));
    } catch (err) {
      setOptionsError(err instanceof Error ? err.message : "读取可用选项失败");
    } finally {
      setLoadingOptions(false);
    }
  }

  const loadingConfig = activity === "starting" || status == null;
  const canPickModel = status?.hasModelOptions === true;
  const canPickEffort = status?.hasEffortOptions === true;
  const activeChoices = openMenu === "model" ? options?.models ?? [] : openMenu === "effort" ? options?.efforts ?? [] : [];
  const activeValue = openMenu === "model" ? options?.currentModel : openMenu === "effort" ? options?.currentEffort : selectedPolicy?.[0] ?? (approval === "auto" ? "auto" : "ask");

  return <div className="platform-status-bar" ref={barRef} aria-label="平台终端状态" data-phase={phase ?? activity}>
    <span className="platform-status-action" title={description}>
      {(running && !recovery || reconnecting) && <span className="platform-status-spin" aria-hidden="true" />}
      <span className="platform-status-text">{description}</span>
      {running && !recovery && <button type="button" className="text-button danger platform-interrupt-btn"
        aria-busy={pending === "interrupt" || undefined} disabled={!!pending} title="停止当前正在执行的轮次"
        onClick={() => void control("interrupt")}>{pending === "interrupt" ? "停止中…" : "停止"}</button>}
    </span>
    {pane.engineId==="dsh" && <DshUsage key={pane.id+platform.terminal} id={pane.id} running={running}/>}
    {recovery ? <div className="platform-controls">
      <button type="button" className="text-button save-progress" aria-busy={pending === "reconnect" || undefined}
        disabled={!!pending || reconnecting} onClick={() => void control("reconnect")}>{pending === "reconnect" ? "重连中…" : "重连会话"}</button>
      {phase === "stalled" && <button type="button" className="text-button save-progress" aria-busy={pending === "interrupt" || undefined}
        disabled={!!pending} onClick={() => void control("interrupt")}>{pending === "interrupt" ? "中断中…" : "中断"}</button>}
    </div> : <div className="platform-status-meta" title={[configuration, usage].filter(Boolean).join(" · ")}>
      <div className="platform-status-config">
        {loadingConfig ? <span className="platform-config-loading" aria-busy="true" title="正在加载可用模型与推理档位…">
          <span className="platform-status-spin" aria-hidden="true" />
          <span>{pane.model ? `${pane.model} · 加载选项…` : "加载模型与档位…"}</span>
        </span> : <>
          {canPickModel ? <button type="button" className="platform-config-trigger platform-config-trigger--model" disabled={locked}
            aria-haspopup="menu" aria-expanded={openMenu === "model"} aria-busy={loadingOptions && openMenu === "model" || undefined}
            title={lockHint ?? (pane.model ? `${pane.model}（点击切换模型）` : "点击切换模型")}
            onClick={() => void toggleMenu("model")}>
            {loadingOptions && openMenu === "model" && <span className="platform-status-spin" aria-hidden="true" />}
            <span>{pending === "options" ? "切换中…" : (pane.model || "模型")}</span>
            <span className="platform-config-caret" aria-hidden="true">▾</span>
          </button> : pane.model ? <span className="platform-config-static platform-config-trigger--model" title={pane.model}>{pane.model}</span> : null}
          {canPickEffort ? <>
            {(canPickModel || pane.model) && <span className="platform-config-sep" aria-hidden="true">·</span>}
            <button type="button" className="platform-config-trigger" disabled={locked}
              aria-haspopup="menu" aria-expanded={openMenu === "effort"} aria-busy={loadingOptions && openMenu === "effort" || undefined}
              title={lockHint ?? "点击切换思考/推理档位"}
              onClick={() => void toggleMenu("effort")}>
              {loadingOptions && openMenu === "effort" && <span className="platform-status-spin" aria-hidden="true" />}
              <span>{effort || "档位"}</span>
              <span className="platform-config-caret" aria-hidden="true">▾</span>
            </button>
          </> : effort ? <>
            {(canPickModel || pane.model) && <span className="platform-config-sep" aria-hidden="true">·</span>}
            <span className="platform-config-static">{effort}</span>
          </> : null}
        </>}
        {(loadingConfig || canPickModel || pane.model || canPickEffort || effort) && <span className="platform-config-sep" aria-hidden="true">·</span>}
        <button type="button" className="platform-config-trigger" disabled={locked}
          aria-haspopup="menu" aria-expanded={openMenu === "approval"} title={lockHint ?? selectedPolicy?.[2] ?? "点击切换审批策略"}
          onClick={() => void toggleMenu("approval")}>
          <span>{pending === "approval" ? "切换中…" : approvalLabel}</span>
          <span className="platform-config-caret" aria-hidden="true">▾</span>
        </button>
      </div>
      {percent && <span className="platform-status-usage" title={usage ?? undefined}>{percent}</span>}
    </div>}
    {openMenu && !recovery && <div className="platform-option-menu" role="menu"
      aria-label={openMenu === "model" ? "切换模型" : openMenu === "effort" ? "切换推理档位" : "切换审批策略"}>
      {openMenu === "approval" ? <>
        {(selectedPolicy ? codexChoices : [["auto", "自动审批", "常规工具调用自动放行"], ["ask", "询问审批", "敏感操作前弹窗确认"]] as const).map(([value, name, hint]) => (
          <button key={value} type="button" role="menuitemradio" className="platform-option-item"
            aria-checked={activeValue === value} onClick={() => {
              if (activeValue === value) { setOpenMenu(null); return; }
              void control("approval", { value }, `已切换为${name}`);
            }}>
            <span className="platform-option-check" aria-hidden="true">{activeValue === value ? "✓" : ""}</span>
            <span className="platform-option-main">
              <strong>{name}</strong>
              <small>{hint}</small>
            </span>
          </button>
        ))}
      </> : loadingOptions && !activeChoices.length ? <p className="platform-option-empty platform-option-loading"><span className="platform-status-spin" aria-hidden="true" /><span>{openMenu === "model" ? "正在加载模型列表…" : "正在加载推理档位…"}</span></p>
        : optionsError ? <p className="platform-option-empty platform-option-error">{optionsError}</p>
        : !activeChoices.length ? <p className="platform-option-empty">{openMenu === "model" ? "当前引擎未提供模型切换列表" : "当前模型未提供推理档位选项"}</p>
        : activeChoices.map((choice, index) => {
          const prevGroup = index > 0 ? activeChoices[index - 1].group : undefined;
          const showGroup = Boolean(choice.group && choice.group !== prevGroup);
          const selected = choice.value === activeValue;
          return <Fragment key={choice.value}>
            {showGroup && <div className="platform-option-group">{choice.group}</div>}
            <button type="button" role="menuitemradio" className="platform-option-item" aria-checked={selected}
              onClick={() => {
                if (selected) { setOpenMenu(null); return; }
                void control("options", openMenu === "model" ? { model: choice.value } : { effort: choice.value },
                  openMenu === "model" ? `已切换模型为 ${choice.name}` : `已切换档位为 ${choice.name}`);
              }}>
              <span className="platform-option-check" aria-hidden="true">{selected ? "✓" : ""}</span>
              <span className="platform-option-label" title={choice.name}>{choice.name}</span>
            </button>
          </Fragment>;
        })}
    </div>}
  </div>;
}
