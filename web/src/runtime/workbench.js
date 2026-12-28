import { animateGroupHandoffs } from "./activity.js";
import { animateWorkstationSnapshot } from "../components/workspace/workstationFx";
import { request } from "../services/api";
import { pageId, pageRetired, remoteWorkbench, onPageRetired, onStateChange, onPortalResync } from "../services/workbenchPage";
import { chatReads } from "../services/navigation";
import { byId, feedback, setBusy } from "./dom.js";
import { attachLayoutControls, renderLayout } from "./layout.js";
import { applyMentionShortcut, picking, renderPeers } from "./mentions.js";
import { makePane, updatePane } from "./pane.js";
import { loadQuota } from "./quota.js";
import { panes, removeMissingWindows } from "../services/terminalRegistry";
import { redundantClockFrame } from "../store/frameClock";
import { displayedSnapshot, isDialogOpen, selectedTopicId, setSnapshot, snapshot, switchingTopic } from "../store/workbenchStore";
import { cachedPrompt, syncTerminal } from "./terminal.js";
import { attachTopicControls, renderTopics } from "./topics.js";

let refreshing;
let nextRefresh;
let retrySnapshot;
let stateFailures = 0;
let retryPortalSync;
let portalSyncVersion = 0;
let portalRetryAttempts = 0;
let portalSyncInFlight = false;
let workbenchStarted = false;
onPageRetired(() => {
  portalSyncVersion++;
  clearTimeout(retrySnapshot);
  clearTimeout(retryPortalSync);
  removeMissingWindows(new Set());
  if (byId("engine-login-dialog")?.open) byId("engine-login-dialog").close();
});
function showSnapshotRetry(message = "") {
  byId("connection-retry-text").textContent = message;
  byId("connection-retry").hidden = !message;
}

function refresh(background = false) {
  const connection = byId("connection");
  if (pageRetired || !connection) return Promise.resolve();
  if (!refreshing) {
    const requestedTopic = selectedTopicId;
    const requestVersion = portalSyncVersion;
    const query = selectedTopicId ? "?topic=" + encodeURIComponent(selectedTopicId) + "&recent=30" : "";
    refreshing = request("/state" + query, {headers:pageId ? {"X-FF-View":pageId} : undefined}).then(data => {
      if (requestVersion !== portalSyncVersion || pageRetired || !connection.isConnected || selectedTopicId !== requestedTopic) return;
      const formOpen = isDialogOpen("new-dialog");
      const samePanes = data.windows.length === panes.size && data.windows.every(w => {
        const pane = panes.get(w.agent.id);
        return pane && pane.generation === w.terminal && pane.view.agent.online === w.agent.online;
      });
      const previous = snapshot;
      setSnapshot(data);
      applyMentionShortcut(data.mentionShortcut);
      if (formOpen && samePanes) {
        // 表单遮住工作区时，继续处理 WebSocket、收件和提示符；关闭后一次绘制最新快照。
        for (const view of data.windows) syncTerminal(panes.get(view.agent.id), view);
      } else {
        normalizeActivities(data);
        if (background === true && samePanes && !switchingTopic && !picking && !stateFailures &&
            !document.body.hasAttribute("data-starting") && redundantClockFrame(displayedSnapshot(), snapshot)) {
          for (const view of data.windows) {
            const pane = panes.get(view.agent.id);
            syncTerminal(pane, view);
            void pane.resumeSavedDraft();
            pane.scheduleDraftDelivery?.();
          }
        } else {
          render();
          if (picking) renderPeers();
        }
      }
      animateGroupHandoffs(data, previous?.recentHandoffs);
      animateWorkstationSnapshot(data,previous,requestedTopic);
      stateFailures = 0;
      showSnapshotRetry();
      connection.textContent = "已连接";
      connection.title = "已连接";
      connection.setAttribute("aria-label", "已连接");
      connection.dataset.state = "online";
      feedback("connection-error");
      clearTimeout(retrySnapshot);
      return data;
    }).catch(error => {
      if (requestVersion !== portalSyncVersion || pageRetired || !connection.isConnected || selectedTopicId !== requestedTopic) return;
      const retrying = remoteWorkbench && error.transientRead;
      stateFailures = retrying ? stateFailures + 1 : 0;
      const label = retrying ? "重连中" : "连接中断";
      connection.textContent = label;
      connection.title = label;
      connection.setAttribute("aria-label", label);
      connection.dataset.state = retrying ? "connecting" : "offline";
      const delayed = stateFailures >= 3;
      showSnapshotRetry(delayed ? "暂未连上主电脑，正在重试…" : "");
      if (!retrying) feedback("connection-error", error.message);
      if (remoteWorkbench && (!retrying || delayed)) document.body.removeAttribute("data-starting");
      clearTimeout(retrySnapshot);
      if (!remoteWorkbench || !document.body.hasAttribute("data-starting"))
        retrySnapshot = setTimeout(refresh, 3000);
    }).finally(() => { refreshing = undefined; if(selectedTopicId!==requestedTopic) void refresh(); });
  }
  return refreshing;
}

async function syncPortal(reconnect = false) {
  const hasWarmSnapshot = reconnect && !!snapshot;
  if (hasWarmSnapshot && portalSyncInFlight) return;
  const version = ++portalSyncVersion;
  const current = () => !pageRetired && version === portalSyncVersion;
  clearTimeout(retrySnapshot);
  clearTimeout(retryPortalSync);
  portalSyncInFlight = true;
  try {
    // Reconnect with an existing snapshot keeps the UI interactive while ETag/304 revalidates in the background.
    if (!hasWarmSnapshot) {
      document.body.dataset.portalStage = "state";
      document.body.setAttribute("data-starting", "");
    }
    if (reconnect) await refreshing;
    if (!current()) return;
    let state = await refresh();
    const topic = selectedTopicId;
    // The first snapshot can select a topic whose timeline needs a scoped request.
    if (state && topic && snapshot.timelineTopic !== topic && current()) state = await refresh();
    if (!current()) return;
    const reads = topic && chatReads.get(topic);
    if (!hasWarmSnapshot && state && reads && snapshot.timelineTopic === topic) document.body.dataset.portalStage = "chat";
    const synced = state && (!topic || (snapshot.timelineTopic === topic &&
      await (reconnect ? reads?.refresh(!hasWarmSnapshot) : reads?.initial)));
    const pendingState = nextRefresh ?? refreshing;
    // A state event can schedule a delayed chat read while the snapshot is in flight.
    const settled = synced && (!pendingState || await pendingState) &&
      (!topic || (reads === chatReads.get(topic) && await reads.settle()));
    if (!current()) return;
    if (selectedTopicId === topic && (settled || (state && reads?.showFailure && reads===chatReads.get(topic)))) {
      portalRetryAttempts = 0;
      document.body.removeAttribute("data-starting");
      if (!settled) reads.scheduleRetry();
    }
    else if (document.body.hasAttribute("data-starting")) {
      const delay = Math.min(12000, 3000 * 2 ** portalRetryAttempts++);
      retryPortalSync = setTimeout(() => { void syncPortal(true); }, delay);
    }
  } finally {
    if (version === portalSyncVersion) portalSyncInFlight = false;
  }
}

function normalizeActivities(data) {
  for (const view of data.windows) {
    // 平台托管终端由后端协议流直接给出权威 activity 与工作计时，禁止用 xterm 屏幕启发式覆盖。
    if (view.effectiveTerminalMode === "platform") continue;
    const pane = panes.get(view.agent.id);
    // 终端代际不一致时，画面还属于上一代进程；不能用它判定新终端的开机状态。
    if (!pane || pane.replaying || pane.generation !== view.terminal || !view.agent.online || pane.socket?.readyState !== WebSocket.OPEN) continue;
    const screen = cachedPrompt(pane).screen;
    if (screen === "blocked") view.activity = "waiting";
    else if (screen === "running" || screen === "active") view.activity = "working";
    else if (screen === "clear" || screen === "draft" || screen === "idle") {
      view.activity = "idle";
      view.workingSince = null;
      view.workingMs = null;
    }
  }
  const byTopic = new Map(data.topics.map(t => [t.id, []]));
  for (const view of data.windows) byTopic.get(view.agent.topicId)?.push(view);
  for (const topic of data.topics) {
    if (topic.status === "finished") { topic.activity = "finished"; continue; }
    const list = byTopic.get(topic.id) || [];
    if (!list.length || list.every(w => !w.agent.online)) topic.activity = "offline";
    else if (list.some(w => w.activity === "working")) topic.activity = "working";
    else if (list.some(w => w.activity === "waiting" || w.inbox.some(m => m.state !== "delivered" && !(m.state === "delivery_uncertain" && m.acknowledged)))) topic.activity = "waiting";
    else if (list.some(w => w.activity === "reading")) topic.activity = "reading";
    else if (list.some(w => w.activity === "starting")) topic.activity = "starting";
    else topic.activity = "idle";
  }
}

function render() {
  const { windows } = snapshot;
  renderTopics();
  // A new engine needs its own terminal parser, key handler and native connection.
  const ids = new Set(windows.filter(({agent}) => !panes.has(agent.id) || panes.get(agent.id).agent.engine === agent.engine).map(view => view.agent.id));
  removeMissingWindows(ids);
  for (const view of windows) {
    if (!panes.has(view.agent.id)) {
      panes.set(view.agent.id, makePane(view.agent));
      loadQuota(view.agent.engine, false, view.agent.project);
    }
    updatePane(panes.get(view.agent.id), view);
  }
  renderLayout();
}


document.querySelectorAll("[data-close]").forEach(button => button.addEventListener("click", () => button.closest("dialog").close()));
document.querySelectorAll("dialog").forEach(dialog => dialog.addEventListener("cancel", event => {
  if (dialog.dataset.busy === "true") event.preventDefault();
}));
function listenForChanges() {
  onStateChange(change => {
    if(change?.scope==="chat")return;
    if (nextRefresh) return;
    const debounce = new Promise(resolve => setTimeout(resolve, 70));
    nextRefresh = debounce.then(async () => {
      // 事件若落在快照请求途中，再取一次，避免使用提交前的旧结果。
      await refreshing;
      nextRefresh = undefined;
      return refresh(change?.scope==="state");
    });
  });
}

function startWorkbench() {
  if (workbenchStarted) return;
  workbenchStarted = true;
  attachTopicControls();
  attachLayoutControls();
  listenForChanges();
  if (remoteWorkbench) {
    byId("connection-retry-button").addEventListener("click", () => {
      clearTimeout(retrySnapshot);
      void refresh();
    });
    onPortalResync(() => { void syncPortal(true); });
    void syncPortal();
  } else {
    document.body.removeAttribute("data-starting");
    void refresh();
  }
}

export { normalizeActivities, refresh, refreshing, render, startWorkbench };
