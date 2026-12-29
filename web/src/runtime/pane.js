import { usesCodexPolicy } from "../services/approvalChoices";
import { pickPaneFiles, showPaneTerminal } from "../services/paneCommands";
import { request } from "../services/api";
import { chooseApproval, labelApproval } from "./approval.js";
import { framedInputBounds } from "./framedPrompt.js";
import { manualInboxDelivery } from "./manualDraft.js";
import { byId, feedback } from "./dom.js";
import { openFiles } from "./files.js";
import { fitPaneToolbar, focusAgent, isLayoutAnimating, renderLayout, saveLayout, togglePaneFocus } from "./layout.js";
import { finishPicker, labelMentionButton, mentionChord, mentionPicker, openPeers, picking } from "./mentions.js";
import { showPreview } from "./preview.js";
import { supervisionStatus } from "../components/workspace/agentSupervision";
import { toast } from "../services/feedback";
import { loadQuota } from "./quota.js";
import { presentPane, mountTerminal, panes } from "../services/terminalRegistry";
import { openPaneSessions } from "./session-history.js";
import { loadShortcuts } from "./shortcuts.js";
import { layout, mentionShortcut, modelLabel, modelTitle, publishFrame, selectedTopicId, snapshot } from "../store/workbenchStore";
import { fitPane, replayReports, sendBytes, syncTerminal } from "./terminal.js";
import { ensureDshCredentials } from "./engine-login.js";
import { refresh, refreshing } from "./workbench.js";

import { engineNames } from "../services/engines";
const bytes = new TextEncoder();
document.addEventListener("pointerdown", event => {
  const input = document.activeElement;
  if (!event.target.closest(".write-inbox") && input?.matches(".pane:is([data-engine=qwen],[data-engine=codebuddy],[data-engine=qoder]) .xterm-helper-textarea") &&
      !input.closest(".terminal-viewport").contains(event.target)) input.blur();
}, {capture:true});
function makePane(agent) {
  const { root, element, term: initialTerm, fit, viewport, slot } = mountTerminal(byId("panes"));
  element.dataset.window = agent.id;
  element.dataset.engine = agent.engine;
  const surface = element.querySelector(".terminal-surface");
  surface.addEventListener("focusin", () => {
    if (layout?.workspaceMode === "tiles" && selectedTopicId === agent.topicId && layout.activeWindowId !== agent.id) {
      layout.activeWindowId = agent.id;
      saveLayout();
      publishFrame();
    }
  });
  surface.id = "terminal-" + agent.id;
  const collapse = element.querySelector(".toggle-collapse");
  collapse.setAttribute("aria-controls", surface.id);
  collapse.onclick = () => {
    if (layout.workspaceMode !== "tiles" || surface.hidden) return focusAgent(agent.id);
    layout.openedIds = layout.openedIds.filter(id => id !== agent.id);
    layout.focusedWindowId = null;
    saveLayout();
    renderLayout(pane);
    publishFrame();
  };
  const actions = element.querySelector(".terminal-actions"), more = actions.querySelector(".pane-more");
  const moreMenu = actions.querySelector(".pane-more-menu");
  const preferences = actions.querySelector(".pane-preferences");
  more.popoverTargetElement = moreMenu;
  const toolbarItems = Array.from(actions.children).filter(item => item !== more && item.matches("button, .pane-preferences"));
  const pane = { root, slot, agent, element, term: initialTerm, fit, viewport, surface, actions, more, moreMenu, toolbarItems, preferences,
    generation:undefined, revision:0 };
  showPaneTerminal.bind(element,()=>{
    fitPane(pane);
    if(pane.view?.effectiveTerminalMode==="platform")pane.term.scrollToBottom();
    pane.term.focus();
    return true;
  });
  const reading = surface.querySelector(".reading-toggle");
  const scrollableEngine = ["qwen","codebuddy","qoder"].includes(agent.engine);
  function setReading(active) {
    reading.setAttribute("aria-pressed", String(active));
    reading.textContent = active ? "返回输入" : "阅读";
  }
  function readHistory() { setReading(true); surface.focus({preventScroll:true}); }
  if (scrollableEngine) {
    viewport.addEventListener("click", event => {
      if (!pane.view?.agent.online || pane.term.hasSelection() || pane.term.modes.mouseTrackingMode !== "none") return;
      const screen = event.target.closest(".xterm-screen");
      if (!screen) return;
      const rect = screen.getBoundingClientRect(), buffer = pane.term.buffer.active;
      const y = Math.floor((event.clientY - rect.top) * pane.term.rows / rect.height) + buffer.viewportY - buffer.baseY;
      const lines = Array.from({length:pane.term.rows}, (_,i)=>buffer.getLine(buffer.baseY+i)?.translateToString(true) || "");
      const {row,bottom,framed} = framedInputBounds(agent.engine, lines);
      // 原生选择菜单和文本拖选仍归 CLI。只把明确的历史输出与输入框分开。
      if (y < 0 || (framed && bottom > row && y < row - 1)) readHistory();
    });
  }
  function pageHistory(page) {
    if (pane.term.buffer.active.type === "normal") pane.term.scrollPages(page);
    else if (pane.agent.engine === "qwen") sendBytes(pane, bytes.encode(page < 0 ? "\x1b[5~" : "\x1b[6~"));
  }
  surface.querySelector(".terminal-paging").onclick = event => {
    const button = event.target.closest("button");
    if (!button || !pane.view?.agent.online) return;
    if (button === reading && reading.getAttribute("aria-pressed") === "true") { setReading(false); pane.term.focus(); return; }
    readHistory();
    if (button.dataset.page) pageHistory(Number(button.dataset.page));
  };
  surface.addEventListener("focusout", event => {
    if (!event.relatedTarget?.closest?.(".terminal-paging")) setReading(false);
  });
  surface.addEventListener("keydown", event => {
    if (event.target !== surface || !scrollableEngine || event.isComposing) return;
    if (event.key === "F6" || event.key === "Enter") { setReading(false); pane.term.focus(); }
    else if (event.key === "PageUp" || event.key === "PageDown") pageHistory(event.key === "PageUp" ? -1 : 1);
    else if (event.key === "ArrowUp" || event.key === "ArrowDown") {
      const up = event.key === "ArrowUp";
      if (pane.term.buffer.active.type === "normal") pane.term.scrollLines(up ? -1 : 1);
      else if (agent.engine === "qwen") sendBytes(pane, bytes.encode(up ? "\x1b[1;2A" : "\x1b[1;2B"));
    } else return;
    event.preventDefault();
    event.stopPropagation();
  });
  moreMenu.addEventListener("click", event => {
    if (event.target.closest("button:not(.shortcuts-toggle), input") && moreMenu.matches(":popover-open")) moreMenu.hidePopover();
  });
  pane.observer = new ResizeObserver(() => {
    if (pane.element.hidden || pane.surface.hidden) return;
    if (isLayoutAnimating()) {
      pane.pendingFit = true;
      return;
    }
    if (pane.fitRaf) return;
    pane.fitRaf = requestAnimationFrame(() => {
      pane.fitRaf = 0;
      if (panes.get(agent.id)!==pane || pane.element.hidden || pane.surface.hidden) return;
      if (isLayoutAnimating()) {
        pane.pendingFit = true;
        return;
      }
      fitPaneToolbar(pane);
      fitPane(pane);
    });
  });
  pane.observer.observe(viewport);
  pane.observer.observe(actions);
  document.fonts?.ready.then(() => {
    if (panes.get(agent.id) === pane && viewport.isConnected) fitPane(pane);
  });
  pane.bindInput = () => {
    const { term } = pane;
    term.onData(text => {
      text = text.replace(replayReports, "");
      if (text) sendBytes(pane, bytes.encode(text));
    });
    term.onBinary(text => {
      const data = text.replace(replayReports, "");
      if (data) sendBytes(pane, Uint8Array.from(data, character => character.charCodeAt(0)));
    });
    term.attachCustomKeyEventHandler(event => {
      if (event.type !== "keydown" || event.isComposing || event.keyCode === 229 || !pane.view?.agent.online) return true;
      if (scrollableEngine && event.key === "F6" && !event.ctrlKey && !event.altKey && !event.shiftKey && !event.metaKey) {
        readHistory();
        event.preventDefault();
        return false;
      }
      if (event.key === "Escape" && picking?.pane === pane && !mentionPicker.open) {
        if (term._core) term._core._keyDownSeen = false;
        finishPicker();
        event.preventDefault();
        return false;
      }
      const chord = mentionChord(event);
      if (chord === mentionShortcut) openPeers(pane);
      else if (chord === "Alt+Shift+F") openFiles(pane);
      else return true;
      if (term._core) term._core._keyDownSeen = false;
      event.preventDefault();
      return false;
    });
  };
  pane.bindInput();

  labelMentionButton(pane);
  const mentionButton = element.querySelector(".insert-agent");
  mentionButton?.addEventListener("mousedown", event => event.preventDefault());
  mentionButton?.addEventListener("click", () => openPeers(pane));
  pickPaneFiles.bind(element,()=>{openFiles(pane);return true;});
  const fileButton = element.querySelector(".insert-file");
  fileButton.addEventListener("mousedown", event => event.preventDefault());
  fileButton.addEventListener("click", () => openFiles(pane));
  const menu = element.querySelector(".shortcut-menu");
  const shortcutsButton = element.querySelector(".shortcuts-toggle");
  shortcutsButton.addEventListener("mousedown", event => event.preventDefault());
  shortcutsButton.popoverTargetElement = menu;
  menu.addEventListener("toggle", event => {
    if (event.newState === "open") loadShortcuts(pane, menu);
  });
  const title = element.querySelector(".terminal-title");
  title.onclick = event => {
    if (layout.workspaceMode !== "tiles") openPaneSessions(pane, "basic");
    else if (event.detail === 0) togglePaneFocus(pane);
  };
  element.querySelector(".pane-header").ondblclick = event => {
    const control = event.target.closest("button, a, [popover]");
    if (!control || control === title) togglePaneFocus(pane);
  };
  element.querySelector(".pane-quota").addEventListener("click", () => loadQuota(agent.engine, true, agent.project));
  const approval = element.querySelector(".pane-approval");
  element.querySelector(".terminal-fallback").onclick=()=>openPaneSessions(pane,"basic");
  approval.onclick = () => chooseApproval(pane).catch(error => feedback(element.querySelector(".pane-error"), error.message));
  element.querySelector(".preview-inbox").addEventListener("click", () => showPreview(pane.message));
  element.querySelector(".pane-delivery-status").onclick=async()=>{
    try {
      const {channel,status,autoReceive,latest}=await request(windowRoute(pane)+"/delivery");
      const receipt=latest?.state==="cancelled" ? "已撤回" : latest?.ignored ? "已忽略" : latest?.stalledReason ? "滞留待重推" :
        latest?.deliveredBy==="steer" ? "已追加到当前轮次" :
        latest?.retryCount && latest?.state!=="delivered" ? "自动重试中（"+latest.retryCount+"/3）" :
        latest?.channel==="pty-pointer" ? "等待领取正文" :
        latest?.channel==="cli-queued" && latest?.state==="delivery_uncertain" ? "CLI 已入队" :
        ({pending:"排队中",writing:"投递中",delivered:"已接收",delivery_uncertain:"待核对"})[latest?.state];
      toast([channel,status,autoReceive?"自动接收已开启":"自动接收已关闭",
        latest && receipt ? latest.id.slice(0,8)+" "+receipt : ""].filter(Boolean).join(" · "));
    } catch (error) { toast(error.message,"error"); }
  };
  const ignore = element.querySelector(".ack-inbox");
  ignore.onclick = async () => {
    const items = pane.view.inbox.filter(canIgnore);
    if (items.length < 2 && !canIgnore(pane.message)) return;
    ignore.disabled = true;
    try {
      const action = items.length > 1 ? "acknowledge-all" : pane.message.id + "/acknowledge";
      await request(windowRoute(pane) + "/inbox/" + action, {method:"POST"});
      await refreshing;
      await refresh();
    } catch (error) {
      pane.receiptErrorId = null;
      feedback(element.querySelector(".pane-error"), error.message);
    } finally { ignore.disabled = false; }
  };
  element.querySelector(".next-inbox").addEventListener("click", () => {
    const messages = pane.view.inbox;
    const current = messages.findIndex(item => item.id === pane.message?.id);
    pane.selectedMessage = messages[(current + 1) % messages.length].id;
    updatePane(pane, pane.view);
  });
  const deliverManually = manualInboxDelivery(pane, windowRoute(pane) + "/input");
  element.querySelector(".write-inbox").addEventListener("mousedown", event => event.preventDefault());
  element.querySelector(".write-inbox").onclick = () => {
    const messageId = pane.message.id;
    return paneAction(pane, () => deliverManually(messageId), messageId);
  };
  const power = element.querySelector(".pane-power"), launcher = element.querySelector(".start-pane");
  async function changePower(start) {
    if (!pane.presentation || pane.presentation.powerAction || start === pane.view.agent.online) return;
    presentPane(pane, {...pane.presentation, powerAction:start ? "start" : "stop"});
    try {
      await paneAction(pane, async () => {
        await request(windowRoute(pane) + (start ? "/start" : "/stop"), {method:"POST"});
        await refreshing;
      });
    } finally {
      if (!panes.has(agent.id)) return;
      const started = start && pane.view.agent.online;
      const origin = started ? launcher.getBoundingClientRect() : null;
      presentPane(pane, {...pane.presentation, powerAction:undefined});
      if (origin?.width && power.getClientRects().length) animatePowerOn(power, origin);
      if (started && pane.view.agent.engine === "dsh") void ensureDshCredentials(pane.view.agent.project);
      if (pane.view && !pane.view.agent.online && !element.hidden && !surface.hidden && document.activeElement === document.body) {
        launcher.focus({preventScroll:true});
      }
    }
  }
  pane.togglePower = () => changePower(!pane.view.agent.online);
  power.onclick = pane.togglePower;
  launcher.onclick = () => changePower(true);
  pane.removeAgent = () => paneAction(pane, () => request(windowRoute(pane), { method:"DELETE" }));
  element.querySelector(".auto-receive input").addEventListener("change", event => paneAction(pane, () =>
    request(windowRoute(pane) + "/auto-receive", { method: "PUT", body: { enabled: event.target.checked } })));
  element.querySelector(".receive-mode").addEventListener("change", event => paneAction(pane, () =>
    request(windowRoute(pane) + "/auto-receive", { method:"PUT", body:{mode:event.target.value} })));
  return pane;
}

function windowRoute(pane) { return "/windows/" + pane.agent.id; }

function animatePowerOn(button, origin) {
  const end = button.getBoundingClientRect();
  const dx = origin.left + origin.width / 2 - end.left - end.width / 2;
  const dy = origin.top + origin.height / 2 - end.top - end.height / 2;
  button.classList.add("power-arriving");
  const motion = button.animate([
    {transform:`translate(${dx}px, ${dy}px) scale(${origin.width / end.width})`, color:"var(--muted)", backgroundColor:"var(--surface)", borderRadius:"50%", easing:"cubic-bezier(.4,0,.2,1)"},
    {offset:.65, transform:"scale(.80)", color:"var(--done-text)", easing:"ease-out"},
    {offset:.80, transform:"scale(1.22)", easing:"ease-in-out"},
    {transform:"scale(1)"}
  ], {duration:620});
  motion.onfinish = motion.oncancel = () => button.classList.remove("power-arriving");
}
// [T09c] 实时输出和连接重放都可能触发多个终端查询回复。
function canIgnore(message) {
  return !message?.acknowledged && (message?.state === "pending" || message?.state === "delivery_uncertain");
}

function updatePane(pane, view) {
  syncTerminal(pane, view);
  void pane.resumeSavedDraft();
  const fallback=pane.element.querySelector(".terminal-fallback");
  fallback.hidden=!view.terminalFallbackReason;
  fallback.title=view.terminalFallbackReason ?? "";
  pane.element.querySelector(".mcp-restart").hidden = !view.mcpRestartRequired;
  labelApproval(pane);
  if (pane.receiptErrorId && !view.inbox.some(item => item.id === pane.receiptErrorId)) {
    feedback(pane.element.querySelector(".pane-error"));
    pane.receiptErrorId = null;
  } else if (!view.inbox.some(item => item.state === "delivery_uncertain")) clearSubmitError(pane);
  pane.scheduleDraftDelivery?.();
  const {agent, inbox, activity} = view;
  pane.element.dataset.activity = activity;
  pane.element.setAttribute("aria-label", "@" + agent.name + " 终端");
  const autoReceive = pane.element.querySelector(".auto-receive input");
  autoReceive.checked = agent.autoReceive;
  const receiveMode = pane.element.querySelector(".receive-mode");
  const immediateOption = receiveMode.querySelector('option[value="immediate"]');
  const canReceiveImmediately = agent.supportsImmediateReceive !== false;
  immediateOption.disabled = !canReceiveImmediately;
  immediateOption.textContent = canReceiveImmediately ? "允许强制打断" : "强制打断（可能断联）";
  receiveMode.value = agent.receiveMode ?? "queued";
  receiveMode.title = !canReceiveImmediately ? "CodeBuddy 自动排队接收。强制打断可能导致断联，仍可手动发送。"
    : receiveMode.value === "queued" ? "支持无损追加时发到当前轮次，其余消息等 Agent 空闲后投递。"
    : agent.engine === "codex" && view.nativeInbox ? "工作中可追加时直接发送；正在输入或等待审批时交给 Codex 队列。"
    : view.nativeInbox && view.effectiveTerminalMode === "platform" ? "支持忙时追加时直接追加；不支持追加的引擎将自动打断当前输出并立即发送（审批中不打断）。"
    : view.nativeInbox ? "立即通知原生会话，处理时机由 CLI 决定。"
    : "CLI 支持忙时追加时立即发送；正在输入、等待审批或无法追加时继续排队。";
  receiveMode.hidden = !agent.receiveMode;
  receiveMode.disabled = !agent.receiveMode || !agent.autoReceive;
  if (!agent.online) pane.element.querySelector(".shortcut-menu:popover-open")?.hidePopover();
  const message = inbox.find(item => item.id === pane.selectedMessage) || inbox.find(item => item.state === "pending") || inbox[0];
  pane.message = message;
  const prefix = message?.fromTopic ? "跨话题 · " + message.fromTopic + " · " : "";
  const cliQueued = message?.state === "delivery_uncertain" && message.nativeOffer === "cli-queued";
  const pointerSent = message?.state === "delivery_uncertain" && message.nativeOffer === "pty-pointer";
  const busy = view.activity === "working" || view.activity === "waiting";
  const cliQueueLabel = busy ? "消息 · 已入 CLI 队列（工作中，空闲后执行）" : "消息 · 已入 CLI 队列，待执行";
  const label = message?.stalledReason ? "滞留待重推" : message?.retryCount ? "自动重试中（"+message.retryCount+"/3）"
    : pointerSent ? "消息 · 等待领取正文" : cliQueued ? cliQueueLabel
    : message?.state === "delivery_uncertain" ? "送达待核对" : "消息";
  const receipt = message?.state !== "pending" || !agent.online ? "" : message.nativeOffer ? " · 等待会话领取" :
    !agent.autoReceive ? " · 自动接收已关闭" : view.deliveryWait ? " · " + view.deliveryWait : "";
  presentPane(pane, {
    id: agent.id, name: agent.name, project: agent.project, engine: engineNames[agent.engine] ?? agent.engine, engineId: agent.engine,
    model: modelLabel(agent), modelTitle: modelTitle(agent), quotaModel: agent.sessionModel ?? agent.model,
    online: agent.online, isLeader: agent.isLeader,
    platform: agent.online && view.effectiveTerminalMode==="platform" ? {
      activity:view.activity, status:view.platformStatus, effort:agent.effort, approval:agent.approval || (usesCodexPolicy(agent.engine) && agent.mode==="never" ? "never" : "ask"), terminal:view.terminal
    } : undefined,
    powerAction: pane.presentation?.powerAction,
    ...supervisionStatus(view,snapshot),
    exitText: activity==="waking" ? "正在唤醒…" : !agent.online ? view.wakeError || (view.terminal ? "终端已退出" + (view.exitCode ? "（" + view.exitCode + "）" : "") : "") : "",
    continuation: view.continuation,
    continuationWait: view.continuationWait ?? null,
    workingMs: view.workingMs ?? null,
    workingSince: view.workingSince ?? null,
    caption: message ? prefix + "来自 @" + message.from + " 的" + label + receipt + (inbox.length > 1 ? " · " + inbox.length + " 条" : "") : "",
    inboxState: pointerSent ? "pointer_sent" : cliQueued ? "cli_queued" : message?.state, inboxCount: inbox.length, ignoreCount: inbox.filter(canIgnore).length, canIgnore: !!message && canIgnore(message)
  });
}

function clearSubmitError(pane) {
  const error = pane.element.querySelector(".pane-error");
  if (error.textContent.endsWith("请核对终端")) {
    feedback(error);
    pane.receiptErrorId = null;
  }
}

async function paneAction(pane, action, messageId = null) {
  pane.receiptErrorId = null;
  feedback(pane.element.querySelector(".pane-error"));
  const previousFocus = document.activeElement;
  try {
    await action();
    await refresh();
    const currentFocus = document.activeElement;
    if (!pane.surface.hidden && !pane.element.hidden && panes.has(pane.agent.id) && currentFocus === previousFocus) {
      if (pane.view.agent.online) pane.term.focus();
      else pane.element.querySelector(".start-pane").focus();
    }
  } catch (error) {
    pane.receiptErrorId = messageId;
    feedback(pane.element.querySelector(".pane-error"), error.message);
    if (!pane.element.getClientRects().length) toast(error.message,"error");
    await refresh();
  }
}

function insert(pane, text) {
  return request(windowRoute(pane) + "/input", { method: "POST", body: { text } });
}


export { bytes, canIgnore, clearSubmitError, engineNames, insert, makePane, paneAction, updatePane, windowRoute };
