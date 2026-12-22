import { byId } from "./dom.js";
import { navigation } from "../services/navigation";
import { confirmAction } from "../services/feedback";
import { movePane, panes } from "../services/terminalRegistry";
import { layout, publishFrame, selectedTopicId, snapshot } from "../store/workbenchStore";
import { fitPane } from "./terminal.js";
import { restoredWorkstation, terminalTileLimit, terminalTiles, workspacePreferences } from "./workspaceModes.js";

const layoutKey = "lx.agent.workbench.layout";
const narrow = matchMedia("(width < 900px)");
function readLayout(topic) {
  let saved;
  try {
    const scoped = topic && localStorage.getItem(layoutKey + "." + topic.id);
    saved = JSON.parse(scoped ?? (topic?.name === "默认话题" ? localStorage.getItem(layoutKey) : null));
  }
  catch { /* 本地存储不可用时，当前页面仍可切换布局。 */ }
  const ids = (snapshot?.windows ?? []).filter(w => w.agent.topicId === topic?.id).map(w => w.agent.id);
  const opened = Array.isArray(saved?.openedIds) ? saved.openedIds :
    Array.isArray(saved?.collapsedIds) ? ids.filter(id => !saved.collapsedIds.includes(id)) : [];
  return {
    ...workspacePreferences({...saved,openedIds:opened}),
    activeWindowId: (saved?.workspaceMode === "code" ? saved.codeActiveWindowId : null) ?? saved?.activeWindowId ?? saved?.primaryWindowId ?? null,
    openedIds: [...new Set(opened)].filter(id => ids.includes(id)).slice(0, terminalTileLimit),
    focusedWindowId: null, workstationFocusedId:restoredWorkstation(saved, ids),
    chatRatio: Number.isFinite(saved?.chatRatio) ? Math.min(.55,Math.max(.27,saved.chatRatio)) : .38
  };
}

function saveLayout() {
  if (!selectedTopicId) return;
  const { focusedWindowId, ...preferences } = layout;
  try { localStorage.setItem(layoutKey + "." + selectedTopicId, JSON.stringify(preferences)); }
  catch { /* 浏览器禁用存储不会影响当前终端。 */ }
}

async function focusAgent(id) {
  const pane = panes.get(id);
  if (!pane || pane.agent.topicId !== selectedTopicId) return;
  if (!narrow.matches && layout.workspaceMode === "chat") layout.workspaceMode = "workstation";
  const tiles = layout.workspaceMode === "tiles";
  const previousDesk = layout.workstationFocusedId;
  const previousAgent = layout.activeWindowId;
  const collapsed = pane.element.dataset.collapsed === "true";
  const wasHidden = !pane.element.getClientRects().length;
  // 页内平铺顺序只记录实际打开的窗格。聚焦或尺寸变化不会改变最早打开的是谁。
  if (tiles && !layout.focusedWindowId && !layout.openedIds.includes(id)) {
    if (layout.openedIds.length >= terminalTileLimit) {
      const currentLayout = layout;
      const oldest = layout.openedIds[0];
      const name = panes.get(oldest)?.agent.name;
      if (!await confirmAction("平铺已达到 " + terminalTileLimit + " 个终端。\n收起最早打开的 @" + name +
        "，并展开 @" + pane.agent.name + "？\n收起后终端仍会运行并接收消息。", {confirmLabel:"收起并展开"})) return;
      if (layout!==currentLayout || layout.openedIds[0]!==oldest || panes.get(id)!==pane) return;
      layout.openedIds.shift();
    }
    layout.openedIds.push(id);
  } else if (!tiles && !layout.openedIds.includes(id) && layout.openedIds.length < terminalTileLimit) {
    // 在工位模式新建或打开的 Agent 同步记入平铺列表，切到多窗口时不至于“凭空消失”。
    layout.openedIds.push(id);
  }
  layout.workspaceSurface = "terminal";
  if (!tiles) layout.workstationFocusedId = id;
  if (layout.focusedWindowId) layout.focusedWindowId = id;
  layout.activeWindowId = id;
  saveLayout();
  renderLayout((collapsed || wasHidden) && tiles ? pane : null);
  publishFrame();
  fitPane(pane);
  if (!tiles && previousDesk !== id) {
    transitionFocus(previousDesk ? pane.element : byId("workstation-focus"), previousDesk ? "agent" : "enter");
  } else if (tiles && previousAgent !== id && !collapsed && !wasHidden && !isLayoutAnimating()) {
    transitionFocus(pane.element, "agent");
  }
  window.dispatchEvent(new CustomEvent("ff:agent-focused",{detail:{topic:pane.agent.topicId,path:pane.agent.project}}));
  if (pane.view.agent.online) pane.term.focus();
  else pane.element.querySelector(".start-pane").focus();
}

function togglePaneFocus(pane) {
  if (layout.workspaceMode !== "tiles" || pane.surface.hidden) return;
  const id = pane.agent.id;
  const title = pane.element.querySelector(".terminal-title");
  const keepFocus = document.activeElement === title;
  layout.focusedWindowId = layout.focusedWindowId === id ? null : id;
  layout.activeWindowId = id;
  renderLayout();
  publishFrame();
  if (keepFocus && !pane.surface.hidden) title.focus({preventScroll:true});
}

let renderLayout = layoutPanes;
function setLayoutProbe(callback) { renderLayout = callback; }

let layoutAnimCount = 0;
let splitDragging = false;
let workspaceWidth = 0, workspaceHeight = 0;
let pendingFitIds = new Set();
let pendingRefitPanes = new Set();
let fitFlushRaf = 0;
let activeStageCleanup = null;
const reducedMotion = matchMedia("(prefers-reduced-motion: reduce)");
let focusMotion;

function transitionFocus(target, view) {
  focusMotion?.cancel();
  if (reducedMotion.matches || document.hidden || !target.getClientRects().length) return;
  // Leave the terminal's character metrics at full size while the mounted pane changes position.
  const transform = view === "overview" ? "scale(.985)" : view === "enter" ? "translateY(4px)" : "translateY(6px)";
  const motion = target.animate([{opacity:.25,transform},{opacity:1,transform:"none"}],
    {duration:view === "agent" ? 190 : 170,easing:"cubic-bezier(.22,1,.36,1)"});
  motion.id = "workbench-focus";
  focusMotion = motion;
  const clear = () => { if (focusMotion === motion) focusMotion = undefined; };
  void motion.finished.then(clear, clear);
}
reducedMotion.addEventListener("change", () => { if (reducedMotion.matches) focusMotion?.cancel(); });
document.addEventListener("visibilitychange", () => { if (document.hidden) focusMotion?.cancel(); });

function isLayoutAnimating() {
  return layoutAnimCount > 0 || splitDragging;
}

function flushActiveStage() {
  if (activeStageCleanup) {
    const cleanup = activeStageCleanup;
    activeStageCleanup = null;
    cleanup();
  }
  for (const pane of panes.values()) {
    pane.element.style.willChange = "";
    if (pane.layoutMotion?.playState === "running") pane.layoutMotion.cancel();
  }
}

function createFlightCard(pane) {
  const card = document.createElement("div");
  card.className = "pane pane-flight";
  card.inert = true;
  card.setAttribute("aria-hidden", "true");
  const activity = pane.element.dataset.activity || "idle";
  card.dataset.activity = activity;
  const title = pane.element.querySelector(".tile-name")?.textContent || pane.agent.name || "Agent";
  const engine = pane.element.querySelector(".tile-engine")?.textContent || "";
  card.innerHTML =
    `<div class="pane-flight-badge">` +
      `<svg class="pane-flight-icon" viewBox="0 0 24 24" aria-hidden="true">` +
        `<rect x="2.5" y="4" width="19" height="16" rx="3" fill="none" stroke="currentColor" stroke-width="1.7"/>` +
        `<path d="M7 9.5l3.2 2.5L7 14.5M12.5 14.5h4.5" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"/>` +
      `</svg>` +
      `<span class="agent-light" aria-hidden="true"></span>` +
      `<span class="pane-flight-title"></span>` +
      (engine ? `<span class="pane-flight-engine"></span>` : "") +
    `</div>`;
  card.querySelector(".pane-flight-title").textContent = title;
  if (engine) card.querySelector(".pane-flight-engine").textContent = engine;
  return card;
}

function animateSiblingsTranslate(before, skipPane = null) {
  // 相邻窗格自适应时只对发生实际位移的窗格做纯位移 translate，绝不用非等比 scale 拉伸终端文字。
  const targets = [];
  for (const [pane, from] of before) {
    if (pane === skipPane) continue;
    const el = pane.element;
    if (el.hidden) continue;
    const to = el.getBoundingClientRect();
    const dx = from.x - to.x, dy = from.y - to.y;
    if (Math.abs(dx) < 1 && Math.abs(dy) < 1) continue;
    targets.push([pane, el, dx, dy]);
  }
  if (!targets.length) return 0;
  const timing = { duration: 160, easing: "cubic-bezier(0.22, 1, 0.36, 1)" };
  for (const [pane, el, dx, dy] of targets) {
    el.style.willChange = "transform, opacity";
    layoutAnimCount++;
    const motion = el.animate(
      [
        { transform: `translate(${dx}px, ${dy}px)`, opacity: 0.88 },
        { transform: "translate(0, 0)", opacity: 1 }
      ],
      timing
    );
    pane.layoutMotion = motion;
    motion.onfinish = motion.oncancel = () => {
      if (pane.layoutMotion === motion) el.style.willChange = "";
      layoutAnimCount = Math.max(0, layoutAnimCount - 1);
      if (layoutAnimCount === 0) schedulePendingFits();
    };
  }
  return targets.length;
}

function schedulePendingFits(ids = [], refitPanes = []) {
  for (const id of ids) pendingFitIds.add(id);
  for (const pane of refitPanes) pendingRefitPanes.add(pane);
  if (isLayoutAnimating() || fitFlushRaf) return;
  fitFlushRaf = requestAnimationFrame(() => {
    fitFlushRaf = 0;
    if (isLayoutAnimating()) return;
    const idsToFit = [...pendingFitIds];
    const panesToRefit = [...pendingRefitPanes];
    pendingFitIds.clear();
    pendingRefitPanes.clear();
    for (const pane of panes.values()) {
      if (!pane.pendingFit) continue;
      pane.pendingFit = false;
      if (!idsToFit.includes(pane.agent.id)) idsToFit.push(pane.agent.id);
      if (!pane.surface.hidden && !panesToRefit.includes(pane)) panesToRefit.push(pane);
    }
    for (const id of idsToFit) {
      const pane = panes.get(id);
      if (pane && !pane.element.hidden) fitPaneToolbar(pane);
    }
    for (const pane of panesToRefit) {
      if (panes.has(pane.agent.id) && !pane.element.hidden && !pane.surface.hidden) fitPane(pane);
    }
  });
}

function layoutPanes(moving = null) {
  // 锁屏会卸载工作台。已排队的尺寸变化回调可能晚于卸载。
  if (!byId("workspace-stage")) return;
  flushActiveStage();
  const ids = snapshot.windows.filter(({ agent }) => agent.topicId === selectedTopicId).map(({ agent }) => agent.id);
  const before = new Map();
  let movingFrom = null;
  let movingWasParent = null;
  let movingOldOrder = "";
  for (const pane of panes.values()) {
    if (pane.agent.topicId !== selectedTopicId) {
      pane.element.hidden = true;
      if (pane.term.options.cursorBlink) pane.term.options.cursorBlink = false;
      pane.layoutFlight?.cancel();
    } else if (moving && !pane.element.hidden) {
      const rect = (pane.element.dataset.collapsed === "true" ? agentRow(pane) : pane.element)?.getBoundingClientRect();
      if (!rect) continue;
      before.set(pane, rect);
      if (pane === moving) {
        movingFrom = rect;
        movingWasParent = pane.element.parentElement;
        movingOldOrder = pane.element.style.order;
      }
      pane.layoutMotion?.cancel();
      pane.layoutFlight?.cancel();
    }
  }
  const opened = layout.openedIds.filter(id => ids.includes(id));
  if (!ids.includes(layout.focusedWindowId)) layout.focusedWindowId = null;
  if (!ids.includes(layout.workstationFocusedId)) {
    const wasFocused=layout.workstationFocusedId!==null;
    layout.workstationFocusedId = null;
    if (wasFocused) {
      saveLayout();
      publishFrame();
    }
  }
  if (opened.length !== layout.openedIds.length || layout.activeWindowId && !ids.includes(layout.activeWindowId)) {
    layout.openedIds = opened;
    if (!ids.includes(layout.activeWindowId)) layout.activeWindowId = null;
    saveLayout();
  }
  applyWorkspaceMode();
  const compact = narrow.matches;
  const isChatOnly = !compact && layout.workspaceMode === "chat";
  const isTiles = layout.workspaceMode === "tiles";
  const left = isChatOnly ? null : isTiles ? layout.focusedWindowId : layout.workstationFocusedId;
  const leftPanes = byId("primary-panes"), rightPanes = byId("panes"), tray = byId("terminal-parking");
  const group = byId("group-workspace"), workspace = byId("workspace-layout");
  group.hidden = !selectedTopicId;
  group.style.setProperty("--chat-ratio",layout.chatRatio);
  applyWorkspaceSurface();
  workspace.hidden = !selectedTopicId || isChatOnly;
  const overviewEl = byId("workstation-overview");
  if (overviewEl) overviewEl.hidden = isChatOnly || isTiles || !!left;
  byId("workstation-focus").hidden = !left;
  byId("workstation-strip").hidden = isChatOnly || isTiles || !left;
  workspaceWidth = workspace.clientWidth;
  workspaceHeight = workspace.clientHeight;
  const tiles = terminalTiles(isTiles && !left ? opened : [], workspaceWidth || group.clientWidth,
    workspaceHeight || group.clientHeight, layout.activeWindowId);
  const folded = ids.filter(id => id !== left && !tiles.visible.includes(id));
  const hasTiles = tiles.visible.length > 0;
  rightPanes.style.setProperty("--terminal-columns", tiles.columns);
  byId("collaboration").hidden = !hasTiles;
  byId("tiles-empty").hidden = !isTiles || !!left || hasTiles;

  const movingCollapsed = !!(moving && folded.includes(moving.agent.id));
  const holdSlotForCollapse = !!(
    moving && movingCollapsed && !reducedMotion.matches &&
    hasTiles && movingWasParent === rightPanes && movingFrom && movingFrom.width > 0
  );
  let placeholder = null;
  if (holdSlotForCollapse) {
    // 阶段 1：用隐形占位保留原网格槽位，飞入顶部托盘前其余窗口保持原位不提前重排。
    placeholder = document.createElement("div");
    placeholder.className = "pane-placeholder";
    placeholder.style.order = movingOldOrder;
    placeholder.setAttribute("aria-hidden", "true");
    rightPanes.append(placeholder);
  }

  const refitPanes = [];
  ids.forEach(id => {
    const pane = panes.get(id), el = pane.element;
    const collapsed = folded.includes(id);
    const target = collapsed ? tray : id === left ? leftPanes : rightPanes;
    const refit = el.parentElement !== target || el.hidden || el.dataset.collapsed !== String(collapsed);
    const entering = !collapsed && (el.hidden || el.dataset.collapsed !== "false" ||
      (id === left && pane.slot !== leftPanes));
    movePane(pane, target, entering);
    el.hidden = false;
    el.style.order = tiles.visible.indexOf(id);
    el.dataset.collapsed = String(collapsed);
    const tag = agentRow(pane);
    if (tag) {
      const expanded=!collapsed && workspace.clientWidth>0;
      tag.dataset.expanded = String(expanded);
      tag.querySelector(".member-name")?.setAttribute("aria-expanded",String(expanded));
    }
    pane.surface.hidden = collapsed;
    const wantBlink = !collapsed;
    if (pane.term.options.cursorBlink !== wantBlink) pane.term.options.cursorBlink = wantBlink;
    const toggle = el.querySelector(".toggle-collapse");
    toggle.setAttribute("aria-expanded", String(!collapsed));
    toggle.title = collapsed ? "展开终端" : "收起终端窗格";
    toggle.textContent = collapsed ? "⤢ 展开" : "⤡ 缩小";
    toggle.hidden = !isTiles && !collapsed;
    const title = el.querySelector(".tile-name");
    const titleAction = isTiles ? layout.focusedWindowId === id ? "恢复平铺" : "聚焦终端" : "Agent 设置";
    title.title = titleAction;
    title.setAttribute("aria-label", titleAction + " · @" + pane.agent.name);
    if (isTiles) title.setAttribute("aria-pressed", String(layout.focusedWindowId === id));
    else title.removeAttribute("aria-pressed");
    if (refit && !collapsed) refitPanes.push(pane);
  });
  if (focusMotion && !focusMotion.effect.target.getClientRects().length) focusMotion.cancel();
  if (moving && !reducedMotion.matches) {
    // 动画期间暂缓工具栏测量与 xterm/ConPTY fit，保证两段式动画全程零变形、满帧运行。
    window.dispatchEvent(new Event("ff:layout-changed"));
    moving.element.scrollIntoView({block:"nearest", inline:"nearest"});
    animatePaneLayout(before, moving, ids, refitPanes, movingCollapsed, placeholder);
    return;
  }
  // 无动画或减弱动态效果时，所有窗格归位后立即按最终列宽收纳按钮、调整 ConPTY 尺寸。
  for (const id of ids) fitPaneToolbar(panes.get(id));
  for (const pane of refitPanes) fitPane(pane);
  if (!moving) return;
  window.dispatchEvent(new Event("ff:layout-changed"));
  moving.element.scrollIntoView({block:"nearest", inline:"nearest"});
  animatePaneLayout(before, moving, [], [], movingCollapsed, null);
}

function agentRow(pane) { return document.querySelector('.tree-agent[data-agent="'+CSS.escape(pane.agent.id)+'"]'); }

function animatePaneLayout(before, moving, deferredIds = [], deferredRefits = [], collapsing = false, placeholder = null) {
  const from = before.get(moving);
  const to = (collapsing ? agentRow(moving) : moving?.element)?.getBoundingClientRect();
  if (!from || !to || !from.width || !from.height || !to.width || !to.height ||
      (from.x === to.x && from.y === to.y && from.width === to.width && from.height === to.height)) {
    placeholder?.remove();
    if (deferredIds.length || deferredRefits.length) schedulePendingFits(deferredIds, deferredRefits);
    return;
  }
  for (const id of deferredIds) pendingFitIds.add(id);
  for (const pane of deferredRefits) pendingRefitPanes.add(pane);

  // 用统一比例的矢量幽灵卡片连接起终点，绝不对真实终端做非等比拉伸。
  const card = createFlightCard(moving);
  Object.assign(card.style, {
    left: to.x + "px",
    top: to.y + "px",
    width: to.width + "px",
    height: to.height + "px"
  });
  document.body.append(card);

  const fromCx = from.x + from.width / 2, fromCy = from.y + from.height / 2;
  const toCx = to.x + to.width / 2, toCy = to.y + to.height / 2;
  const dx = fromCx - toCx, dy = fromCy - toCy;
  const uniformRatio = collapsing
    ? Math.min(2.4, Math.max(1.28, Math.min(from.width / to.width, from.height / to.height) * 0.72 + 0.56))
    : Math.max(0.28, Math.min(0.68, Math.max(from.width / to.width, from.height / to.height)));

  // 缩小：先向原窗口中心等比缩减，再飞到顶部胶囊；展开：从顶部胶囊等比放大到目标中心。
  const frames = collapsing
    ? [
        { transform: `translate(${dx}px, ${dy}px) scale(${uniformRatio})`, opacity: 0.94, offset: 0 },
        { transform: `translate(${dx}px, ${dy}px) scale(${Math.max(0.76, uniformRatio * 0.56)})`, opacity: 0.98, offset: 0.36 },
        { transform: "translate(0, 0) scale(1)", opacity: 0.18, offset: 1 }
      ]
    : [
        { transform: `translate(${dx}px, ${dy}px) scale(${uniformRatio})`, opacity: 0.96, offset: 0 },
        { transform: "translate(0, 0) scale(0.88)", opacity: 0.94, offset: 0.62 },
        { transform: "translate(0, 0) scale(1)", opacity: 0, offset: 1 }
      ];

  const duration = collapsing ? 200 : 190;
  const timing = { duration, easing: "cubic-bezier(0.22, 1, 0.36, 1)" };

  // 飞行期间先淡隐目标容器，落位后再平滑显现，避免双影或文字突变。
  moving.element.style.opacity = "0";
  layoutAnimCount++;

  if (!collapsing) {
    // 展开时先让其余窗格纯位移让出槽位，与矢量卡片飞入同步。
    animateSiblingsTranslate(before, moving);
  }

  let finished = false;
  const flight = card.animate(frames, timing);
  moving.layoutFlight = flight;

  const completeStage = (canceled = false) => {
    if (finished) return;
    finished = true;
    if (activeStageCleanup === cancelStage) activeStageCleanup = null;
    card.remove();
    if (moving.layoutFlight === flight) moving.layoutFlight = null;
    moving.element.style.opacity = "";

    if (!canceled && !reducedMotion.matches) {
      // 目标卡片/窗格落位淡入
      const reveal = (collapsing ? agentRow(moving) ?? moving.element : moving.element).animate(
        collapsing
          ? [{ opacity: 0, transform: "scale(0.92)" }, { opacity: 1, transform: "scale(1)" }]
          : [{ opacity: 0 }, { opacity: 1 }],
        { duration: 110, easing: "ease-out" }
      );
      moving.layoutMotion = reveal;
    }

    if (placeholder) {
      // 阶段 2：已飞入顶部托盘后，再移除原占位，让其余窗格纯位移平滑自适应。
      const siblingBefore = new Map();
      if (!canceled && !reducedMotion.matches) {
        for (const pane of panes.values()) {
          if (pane !== moving && !pane.element.hidden && pane.element.parentElement === placeholder.parentElement) {
            siblingBefore.set(pane, pane.element.getBoundingClientRect());
          }
        }
      }
      placeholder.remove();
      window.dispatchEvent(new Event("ff:layout-changed"));
      if (!canceled && !reducedMotion.matches) {
        animateSiblingsTranslate(siblingBefore, moving);
      }
    }

    layoutAnimCount = Math.max(0, layoutAnimCount - 1);
    if (layoutAnimCount === 0) schedulePendingFits();
  };

  const cancelStage = () => {
    flight.cancel();
    completeStage(true);
  };
  activeStageCleanup = cancelStage;
  flight.onfinish = () => completeStage(false);
  flight.oncancel = () => completeStage(true);
}

function fitPaneToolbar(pane) {
  const {actions, more, moreMenu, toolbarItems, preferences} = pane;
  const notice = actions.querySelector(".continuation-status");
  const gap = pane.toolbarGap ?? (pane.toolbarGap = parseFloat(getComputedStyle(actions).columnGap) || 0);
  const available = actions.clientWidth - (notice ? gap : 0);
  if (available <= 0 || available === pane.toolbarWidth) return;
  pane.toolbarWidth = available;
  const focused = document.activeElement;
  const hadMenuFocus = moreMenu.contains(focused);
  if (moreMenu.matches(":popover-open")) moreMenu.hidePopover();
  // 用同一份控件测量宽度，展开后恢复原来的位置和操作顺序。
  let anchor = notice ?? more;
  for (let index = toolbarItems.length - 1; index >= 0; index--) {
    const item = toolbarItems[index];
    if (item.parentElement === moreMenu) actions.insertBefore(item, anchor);
    anchor = item;
  }
  const priority = toolbarItems.filter(item => !item.hidden && item !== preferences)
    .concat(preferences.hidden ? [] : [preferences]);
  let used = more.offsetWidth;
  for (let index = 0; index < priority.length; index++) {
    used += priority[index].offsetWidth + gap;
    if (used > available) {
      moreMenu.prepend(...priority.slice(index));
      break;
    }
  }
  more.dataset.overflow = String(moreMenu.childElementCount > 0);
  if (moreMenu.contains(focused)) more.focus({preventScroll:true});
  else if (hadMenuFocus) focused.focus({preventScroll:true});
}

function applyWorkspaceMode() {
  const stage=byId("workspace-stage");
  const open=layout.agentInspectorOpen;
  stage.dataset.mode=layout.workspaceMode;
  stage.dataset.panel=String(open);
  byId("inspector-shell").hidden=!open;
  byId("inspector-divider").hidden=!open;
  byId("toggle-inspector").setAttribute("aria-expanded",String(open));
  applyInspectorRatio();
}

function applyWorkspaceSurface() {
  const group=byId("group-workspace");
  const compact=narrow.matches;
  const chatOnly=!compact && layout.workspaceMode==="chat";
  const chatHidden=!compact && layout.workspaceMode==="tiles" && layout.tilesChatHidden;
  group.dataset.mode=compact && layout.workspaceMode==="chat" ? "workstation" : layout.workspaceMode;
  group.dataset.surface=chatOnly ? "chat" : layout.workspaceSurface;
  group.dataset.compact=String(compact);
  group.dataset.chatHidden=String(chatHidden);
  byId("chat-divider").hidden=compact || chatHidden || chatOnly;
  byId("chat-divider").setAttribute("aria-valuenow",String(Math.round(layout.chatRatio*100)));
}

function applyInspectorRatio() {
  const value=layout.agentInspectorRatio;
  byId("workspace-stage").style.setProperty("--panel-ratio",value);
  const divider=byId("inspector-divider");
  divider.setAttribute("aria-valuenow",String(Math.round(value*100)));
  divider.setAttribute("aria-valuetext","右侧预览 "+Math.round(value*100)+"%");
}

function resizeInspector(position) {
  const stageWidth=byId("workspace-stage").clientWidth;
  if (stageWidth<=0) return;
  layout.agentInspectorRatio=Math.min(.9,Math.max(.22,1-position/stageWidth));
  applyInspectorRatio();
  publishFrame();
}

function attachLayoutControls() {
  const workspace=byId("workspace-layout"), group=byId("group-workspace");
  const observer=new ResizeObserver(()=>{
    if (!snapshot || !layout || splitDragging) return;
    if (workspace.clientWidth!==workspaceWidth || workspace.clientHeight!==workspaceHeight ||
        String(narrow.matches)!==group.dataset.compact) renderLayout();
  });
  observer.observe(workspace);
  observer.observe(group);
  window.addEventListener("resize",flushActiveStage);
  narrow.addEventListener("change",()=>{if (snapshot && layout) renderLayout();});
  const change=(update)=>{
    if (!layout) return;
    Object.assign(layout,update);
    saveLayout();
    renderLayout();
    publishFrame();
    window.dispatchEvent(new Event("ff:layout-changed"));
  };
  const modes=["chat","workstation","tiles"];
  const effectiveWorkspaceMode=()=>narrow.matches && layout?.workspaceMode==="chat" ? "workstation" : layout?.workspaceMode;
  const returnToWorkstations=()=>{
    const id=layout?.workstationFocusedId;
    if (!id || effectiveWorkspaceMode()!=="workstation" || layout.workspaceSurface==="chat" && narrow.matches) return;
    change({workstationFocusedId:null});
    const overview=byId("workstation-overview");
    if (overview) {
      const target=CSS.escape(id);
      overview.querySelector(`[data-workstation="${target}"] .desk-bubble-open, [data-mobile-agent="${target}"] .mobile-agent-open`)?.focus({preventScroll:true});
      transitionFocus(overview,"overview");
    }
  };
  const handleWorkstationEscape=e=>{
    if (e.key!=="Escape" || e.defaultPrevented || e.isComposing || e.repeat || e.metaKey || e.ctrlKey || e.shiftKey ||
        effectiveWorkspaceMode()!=="workstation" || !layout.workstationFocusedId ||
        narrow.matches && layout.workspaceSurface==="chat" || document.querySelector("dialog[open], :popover-open") ||
        !e.altKey && e.target instanceof Element && e.target.closest(".xterm")) return false;
    e.preventDefault();
    e.stopPropagation();
    returnToWorkstations();
    return true;
  };
  Object.assign(navigation,{
    setWorkspaceMode:mode=>{
      if (!layout || !modes.includes(mode) || mode===layout.workspaceMode) return;
      const ids=snapshot.windows.filter(({agent})=>agent.topicId===selectedTopicId).map(({agent})=>agent.id);
      if (mode==="tiles" && !layout.openedIds.length && ids.length) layout.openedIds=ids.slice(0,terminalTileLimit);
      change({workspaceMode:mode,focusedWindowId:null,workstationFocusedId:null,workspaceSurface:mode==="chat"?"chat":"terminal"});
    },
    expandAllTiles:()=>{
      if (!layout || layout.workspaceMode!=="tiles" || !snapshot) return;
      const groupWindows=snapshot.windows.filter(({agent})=>agent.topicId===selectedTopicId);
      const onlineFirst=[...groupWindows.filter(({agent})=>agent.online), ...groupWindows.filter(({agent})=>!agent.online)];
      const next=[...layout.openedIds];
      for (const {agent} of onlineFirst) {
        if (next.length >= terminalTileLimit) break;
        if (!next.includes(agent.id)) next.push(agent.id);
      }
      change({openedIds:next,focusedWindowId:null,workspaceSurface:"terminal"});
    },
    focusWorkstation:id=>{
      if (!layout) return;
      const effective=effectiveWorkspaceMode();
      if (effective==="workstation" || effective==="tiles") void focusAgent(id);
    },
    returnToWorkstations,
    toggleTilesChat:()=>{if (layout?.workspaceMode==="tiles") change({tilesChatHidden:!layout.tilesChatHidden});},
    showWorkspaceSurface:workspaceSurface=>change(workspaceSurface==="chat" && !narrow.matches
      ? {workspaceSurface,tilesChatHidden:false} : {workspaceSurface}),
    toggleInspector:()=>{if (layout) change({agentInspectorOpen:!layout.agentInspectorOpen});},
    openInspector:()=>{if (layout && !layout.agentInspectorOpen) change({agentInspectorOpen:true});},
    setInspectorWide:wide=>change({agentInspectorOpen:true,agentInspectorRatio:wide ? .72 : .36})
  });
  // Let chat and composer dismiss their own inline pickers before plain Escape returns to the grid.
  window.addEventListener("keydown",e=>{if (!e.altKey) handleWorkstationEscape(e);});
  window.addEventListener("keydown",e=>{
    if (!layout || e.defaultPrevented || e.isComposing || e.repeat || e.metaKey ||
        e.getModifierState("AltGraph") || document.querySelector("dialog[open]")) return;
    if (e.altKey && handleWorkstationEscape(e)) return;
    if (!e.ctrlKey) return;
    if (e.code==="KeyB" && e.altKey && !e.shiftKey) {
      e.preventDefault();
      e.stopPropagation();
      navigation.toggleInspector();
    } else if (e.code==="KeyE" && e.shiftKey && !e.altKey) {
      e.preventDefault();
      e.stopPropagation();
      navigation.setWorkspaceMode(modes[(modes.indexOf(layout.workspaceMode)+1)%modes.length]);
    }
  },true);
  attachDivider(byId("inspector-divider"),byId("workspace-stage"),resizeInspector);
  attachDivider(byId("chat-divider"),group,position=>{
    const width=group.clientWidth-byId("chat-divider").offsetWidth;
    if (narrow.matches || width<=0) return;
    const fraction=position/width;
    layout.chatRatio=Math.min(.55,Math.max(.27,fraction));
    group.style.setProperty("--chat-ratio",layout.chatRatio);
    byId("chat-divider").setAttribute("aria-valuenow",String(Math.round(layout.chatRatio*100)));
  });
}

function attachDivider(divider, area, resize) {
  let offset;
  let dragRaf = 0;
  let dragClientX = 0;
  let areaLeft = 0;
  divider.addEventListener("pointerdown", event => {
    if (!event.isPrimary || event.button !== 0) return;
    const dividerRect = divider.getBoundingClientRect();
    areaLeft = area.getBoundingClientRect().left;
    offset = event.clientX - dividerRect.left;
    splitDragging = true;
    area.dataset.dragging = "true";
    divider.setPointerCapture(event.pointerId);
  });
  divider.addEventListener("pointermove", event => {
    if (!divider.hasPointerCapture(event.pointerId)) return;
    dragClientX = event.clientX;
    if (dragRaf) return;
    dragRaf = requestAnimationFrame(() => {
      dragRaf = 0;
      resize(dragClientX - areaLeft - offset);
    });
  });
  divider.addEventListener("lostpointercapture", () => {
    if (dragRaf) {
      cancelAnimationFrame(dragRaf);
      dragRaf = 0;
      resize(dragClientX - areaLeft - offset);
    }
    splitDragging = false;
    delete area.dataset.dragging;
    renderLayout();
    saveLayout();
    window.dispatchEvent(new Event("ff:layout-changed"));
    schedulePendingFits();
  });
  divider.addEventListener("keydown", event => {
    const step = { ArrowLeft: -24, ArrowRight: 24 }[event.key];
    if (!step) return;
    event.preventDefault();
    resize(divider.getBoundingClientRect().left - area.getBoundingClientRect().left + step);
    renderLayout();
    saveLayout();
  });
}

export { attachLayoutControls, fitPaneToolbar, focusAgent, isLayoutAnimating, layoutKey, narrow, readLayout, renderLayout, saveLayout, setLayoutProbe, togglePaneFocus };
