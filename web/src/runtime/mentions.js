import { insertInPane } from "../services/paneCommands";
import { request } from "../services/api";
import { byId, feedback, node } from "./dom.js";
import { fitPaneToolbar } from "./layout.js";
import { windowRoute } from "./pane.js";
import { panes } from "../services/terminalRegistry";
import { isDialogOpen, mentionShortcut, setMentionShortcut, snapshot } from "../store/workbenchStore";
import { sendControl } from "./terminal.js";
import { refresh } from "./workbench.js";
import { remoteOnline } from "../services/navigation";
import { approvedGroupRecipients } from "../services/permanentGroups";
import { crossProjectTopics, eligibleLocalGroups, includedMember, groupLinkSides } from "../services/groupLinks";

const mentionPicker = byId("agents-dialog");
const peerSearch = byId("peer-search");
const peerOptions = byId("agent-options");
const peerStatus = byId("peer-status");
const defaultMentionKey = "Alt+Shift+A";
let picking;
let pickerSequence = 0;
let mentionNoticeTimer;

function mentionChord(event) {
  if (event.metaKey || event.getModifierState("AltGraph") || !(event.ctrlKey || event.altKey)) return null;
  const letter = /^(?:Key([A-Z])|Digit([0-9]))$/.exec(event.code);
  if (!letter) return null;
  return [event.ctrlKey && "Ctrl", event.altKey && "Alt", event.shiftKey && "Shift", letter[1] || letter[2]].filter(Boolean).join("+");
}

function labelMentionButton(pane) {
  const button = pane.element.querySelector(".insert-agent");
  if (!button) return;
  const key = button.querySelector(".mention-key");
  if (key) key.textContent = "(" + mentionShortcut + ")";
  button.title = "指定在线 Agent（" + mentionShortcut + "）";
  button.setAttribute("aria-keyshortcuts", mentionShortcut.replace("Ctrl", "Control"));
}

function applyMentionShortcut(value) {
  if ((value || defaultMentionKey) === mentionShortcut) return;
  setMentionShortcut(value || defaultMentionKey);
  for (const pane of panes.values()) {
    labelMentionButton(pane);
    pane.toolbarWidth = null;
    fitPaneToolbar(pane);
  }
}

function composerTarget(pane) {
  const field = pane?.element?.querySelector(".pane-composer textarea");
  if (!field || field.disabled || field.readOnly) return null;
  if (pane.surface?.dataset.conversation) return field;
  if (document.activeElement === field) return field;
  if (!pane.element.querySelector(".terminal-viewport")?.contains(document.activeElement) && field.value.length > 0) return field;
  return null;
}

function positionPeers() {
  if (!picking || !mentionPicker.open) return;
  const {pane, screen, composer, anchor} = picking;
  const margin = 6;
  const desired = peerSearch.offsetHeight + Math.min(190, peerOptions.scrollHeight) + peerStatus.offsetHeight + 28;
  if (composer) {
    const box = (anchor || composer).getBoundingClientRect();
    const button = pane.element.querySelector(".insert-agent");
    const buttonRect = button?.getBoundingClientRect();
    const x = buttonRect?.width ? buttonRect.left : box.left;
    const above = box.top - 2 * margin, below = innerHeight - box.bottom - 2 * margin;
    const putAbove = above >= desired || above >= below;
    mentionPicker.style.maxHeight = Math.max(0, putAbove ? above : below) + "px";
    mentionPicker.style.left = Math.max(margin, Math.min(x, innerWidth - margin - mentionPicker.offsetWidth)) + "px";
    mentionPicker.style.top = Math.max(margin, putAbove ? box.top - margin - mentionPicker.offsetHeight : box.bottom + margin) + "px";
    return;
  }
  const rect = screen.getBoundingClientRect(), term = pane.term, buffer = term.buffer.active;
  const row = Math.max(0, Math.min(term.rows - 1, buffer.baseY + buffer.cursorY - buffer.viewportY));
  const cellHeight = rect.height / term.rows;
  const x = rect.left + buffer.cursorX * rect.width / term.cols;
  const y = Math.max(margin, Math.min(innerHeight - margin, rect.top + row * cellHeight));
  const above = y - 2 * margin, below = innerHeight - y - cellHeight - 2 * margin;
  const putAbove = above >= desired || above >= below;
  mentionPicker.style.maxHeight = Math.max(0, putAbove ? above : below) + "px";
  mentionPicker.style.left = Math.max(margin, Math.min(x, innerWidth - margin - mentionPicker.offsetWidth)) + "px";
  mentionPicker.style.top = Math.max(margin, putAbove ? y - margin - mentionPicker.offsetHeight : y + cellHeight + margin) + "px";
}

function closePeerPicker() {
  if (!mentionPicker.open) return;
  if (document.activeElement instanceof HTMLElement && mentionPicker.contains(document.activeElement)) {
    document.activeElement.blur();
  }
  mentionPicker.close();
}

function focusTerminalInput(pane) {
  const core = pane.term._core;
  if (core) {
    core._keyDownSeen = false;
    core._keyPressHandled = false;
    core._unprocessedDeadKey = false;
  }
  // 强制刷新模态层移除后的样式树，确保 textarea 在非 inert 状态下重新建立输入法上下文。
  void document.body.offsetHeight;
  if (document.activeElement === pane.term.textarea) pane.term.blur();
  core?._syncTextArea?.();
  pane.term.focus();
  requestAnimationFrame(() => {
    if (picking || isDialogOpen() || !pane.view?.agent.online || pane.element.hidden || pane.surface.hidden) return;
    if (core) core._keyDownSeen = false;
    core?._syncTextArea?.();
    if (document.activeElement !== pane.term.textarea) pane.term.focus();
  });
}

function matchesPeer(text, query) {
  let i = 0;
  for (const character of text.toLocaleLowerCase()) {
    if (character !== query[i]) continue;
    if (++i === query.length) return true;
  }
  return !query.length;
}

function selectPeer(button, scroll = false) {
  peerOptions.querySelector('[aria-selected="true"]')?.setAttribute("aria-selected", "false");
  picking.selected = button || null;
  if (!button) { peerSearch.removeAttribute("aria-activedescendant"); return; }
  button.setAttribute("aria-selected", "true");
  peerSearch.setAttribute("aria-activedescendant", button.id);
  if (scroll) button.scrollIntoView({block:"nearest"});
}

function renderPeers(reset = false) {
  const state = picking;
  if (!state) return;
  const {pane} = state;
  const invalidSocket = !state.composer && (pane.socket !== state.socket || pane.socket.readyState !== WebSocket.OPEN);
  const invalidComposer = state.composer && !state.composer.isConnected;
  if (!pane.view?.agent.online || invalidSocket || invalidComposer ||
      pane.generation !== state.generation || panes.get(pane.agent.id) !== pane || pane.element.hidden || pane.surface.hidden) {
    cancelPeerSource();
    return;
  }
  if (!mentionPicker.open) return;
  const query = [...peerSearch.value.trim().toLocaleLowerCase().replace(/^@/, "")];
  const topics = new Map(snapshot.topics.map(t => [t.id, t.name]));
  const leader = pane.agent.isLeader;
  const source = snapshot.topics.find(topic=>topic.id===pane.agent.topicId);
  const otherProjects = crossProjectTopics(snapshot,source);
  const allowedGroups = new Set(source?.leaderWindowId ? eligibleLocalGroups(snapshot,source)
    .filter(group=>group.leaderWindowId).map(group=>group.id) : []);
  const linked = new Map(groupLinkSides(snapshot.groupLinks,pane.agent.topicId)
    .filter(link=>allowedGroups.has(link.id)&&includedMember(link.mode,link.members,pane.agent.id,leader)).map(link=>[link.id,link]));
  const remotes = (snapshot.federation?.remotes ?? []).filter(r => leader && r.topicId === pane.agent.topicId && remoteOnline(r) && !r.deniedAgentIds?.includes(pane.agent.id))
    .map(r => ({id:r.id, online:true, name:r.agentName, title:r.nodeName, topic:topics.get(r.topicId) ?? "", same:true,
      address:"@" + r.id, label:"外部 · " + r.nodeName}));
  const contacts = (snapshot.federation?.contacts ?? []).filter(c=>leader && c.windowId===pane.agent.id && c.online && c.canMention)
    .map(c=>({id:c.id, online:true, name:c.name, title:c.nodeName, topic:"", same:true, address:"@"+c.id, label:"回信 · "+c.nodeName}));
  const externalNames = new Set([...remotes, ...contacts].map(item => item.name.toLocaleLowerCase()));
  const locals = snapshot.windows.filter(w => w.agent.id !== pane.agent.id &&
    (w.agent.topicId===pane.agent.topicId ||
      !pane.agent.dedicatedReadOnly && !w.agent.dedicatedReadOnly && linked.has(w.agent.topicId) &&
      includedMember(linked.get(w.agent.topicId).peerMode,linked.get(w.agent.topicId).peerMembers,w.agent.id,w.agent.isLeader))).map(({agent,terminal}) => {
    const topic = topics.get(agent.topicId) ?? "", same = agent.topicId === pane.agent.topicId;
    const project = otherProjects.get(agent.topicId)?.project;
    const baseLabel = project ? project + " · " + topic : (same ? "" : topic);
    const label = agent.online ? (baseLabel || undefined) : [baseLabel, "离线 · 可唤醒"].filter(Boolean).join(" · ");
    const qualify = !same || agent.name === "全部" || externalNames.has(agent.name.toLocaleLowerCase());
    return {id:agent.id, terminal:agent.online ? (terminal ?? "") : "", online:agent.online, name:agent.name, title:agent.sessionTitle || "", topic, same,
      label, address:"@" + (qualify && topic ? topic + "/" : "") + agent.name};
  });
  const groupMembers=approvedGroupRecipients(snapshot.federation?.groups,pane.agent.topicId,pane.agent.id)
    .filter(member=>member.online&&member.engine).map(member=>({id:member.key, online:true, name:member.name, title:member.user, topic:member.topic,
      same:false, address:"@"+member.key, label:member.topic+" · "+member.user}));
  const rows = [...locals, ...remotes, ...contacts, ...groupMembers].filter(row => [row.name,row.title,row.topic,row.address,row.label??""].some(field => matchesPeer(field, query)))
    .sort((a,b) => Number(b.same) - Number(a.same) || Number(b.online) - Number(a.online));
  if (snapshot.topics.some(topic=>topic.id===pane.agent.topicId && topic.leaderWindowId===pane.agent.id && topic.status==="active")
      && matchesPeer("全部", query))
    rows.push({id:"@全部", online:true, name:"全部", address:"@全部", label:"群发 · 本话题组员"});
  const signature = JSON.stringify(rows);
  if (!reset && state.signature === signature) return;
  state.signature = signature;
  const previous = state.selected;
  peerOptions.replaceChildren(...rows.map(row => {
    const button = node("button", "mention-choice");
    button.type = "button";
    button.id = "peer-" + row.id;
    button.tabIndex = -1;
    button.dataset.id = row.id;
    button.dataset.address = row.address;
    if (row.terminal !== undefined) button.dataset.terminal = row.terminal;
    button.setAttribute("role", "option");
    button.setAttribute("aria-selected", "false");
    button.append(node("strong", "", "@" + row.name), node("small", "", row.label ?? row.topic));
    button.title = [row.address, row.title].filter(Boolean).join(" · ");
    button.onmousedown = event => event.preventDefault();
    button.onclick = () => confirmPeer(button);
    return button;
  }));
  const keep = previous && [...peerOptions.children].find(b => b.id === previous.id && b.dataset.terminal === previous.dataset.terminal);
  if (!reset && previous && !keep) state.reselect = true;
  if (reset) state.reselect = false;
  selectPeer(!reset && keep || (!state.reselect && peerOptions.firstElementChild));
  peerStatus.textContent = state.reselect ? "上次选择的 Agent 状态已变化，请重新选择。" : rows.length ? "" : "没有匹配的 Agent";
  positionPeers();
}

function openPeers(pane) {
  if (picking || !pane.view?.agent.online || pane.surface?.dataset.conversation) return;
  if (!snapshot.mentionShortcut) {
    feedback(pane.element.querySelector(".pane-error"), "请在下次启动新版工作台后使用在线 Agent 选择器。");
    return;
  }
  const composer = composerTarget(pane);
  if (composer) {
    const anchor = pane.element.querySelector(".pane-composer .chat-compose-box") || composer;
    const state = {pane, generation:pane.generation, composer, anchor, request:++pickerSequence};
    picking = state;
    showPeers(pane, state.request);
    return;
  }
  if (!pane.socket || pane.socket.readyState > WebSocket.OPEN) return;
  const screen = pane.element.querySelector(".xterm-screen");
  if (!screen) return;
  const state = {pane, socket:pane.socket, generation:pane.generation, screen, request:++pickerSequence};
  picking = state;
  state.disconnect = () => { if (picking === state) cancelPeerSource(); };
  state.socket.addEventListener("close", state.disconnect);
  pane.element.querySelector(".insert-agent")?.setAttribute("aria-busy","true");
  // A second browser can observe the shared ready prompt before its own socket opens.
  state.onOpen = () => {
    if (picking === state && pane.socket === state.socket) sendControl(pane, {type:"mention-picker", open:true, request:state.request});
  };
  if (state.socket.readyState === WebSocket.OPEN) state.onOpen();
  else state.socket.addEventListener("open", state.onOpen, {once:true});
}

function cancelPeerSource() {
  const {pane} = picking;
  clearTimeout(mentionNoticeTimer);
  feedback("mention-notice", "已取消 @" + pane.agent.name + " 的选择，来源窗格已关闭、切换或离开当前视图。");
  mentionNoticeTimer = setTimeout(() => feedback("mention-notice"), 6000);
  if (mentionPicker.open) closePeerPicker();
  else finishPicker();
}

function showPeers(pane, request) {
  const state = picking;
  if (!state || state.request !== request || state.pane !== pane || (!state.composer && state.socket !== pane.socket) || mentionPicker.open) return;
  if (isDialogOpen() || pane.element.hidden || pane.surface.hidden) { finishPicker(); return; }
  const {screen, composer, anchor} = state;
  pane.element.querySelector(".insert-agent")?.removeAttribute("aria-busy");
  peerSearch.value = "";
  if (document.activeElement instanceof HTMLElement) document.activeElement.blur();
  mentionPicker.show();
  peerSearch.focus({preventScroll:true});
  renderPeers(true);
  state.resize = new ResizeObserver(positionPeers);
  if (composer) {
    state.resize.observe(anchor || composer);
  } else {
    state.resize.observe(screen);
    state.cursor = pane.term.onCursorMove(positionPeers);
    state.scroll = pane.term.onScroll(positionPeers);
  }
}

async function confirmPeer(button) {
  const state = picking;
  if (!state || !button || state.sending || !peerOptions.contains(button)) return;
  const {pane, generation, composer} = state, {id, terminal, address} = button.dataset;
  if (composer) {
    if (!address) return;
    state.handledFocus = true;
    closePeerPicker();
    finishPicker();
    return insertInPane.request(pane.element,{ text: address, kind: "mention" });
  }
  state.sending = true;
  try {
    await request(windowRoute(pane) + "/mention", {method:"POST",
      body:{sourceTerminal:generation, targetId:id, targetTerminal:terminal}});
    if (picking === state) {
      closePeerPicker();
      // 原生 close 事件延迟至后续帧；确认选人后立即恢复终端，接住紧随其后的输入法事件。
      finishPicker();
    }
  } catch (error) {
    await refresh();
    if (picking === state) { peerStatus.textContent = error.message; positionPeers(); }
  } finally { state.sending = false; }
}

peerSearch.addEventListener("input", () => renderPeers(true));
peerSearch.addEventListener("compositionstart", () => { if (picking) picking.composing = true; });
peerSearch.addEventListener("compositionend", () => { if (picking) picking.composing = false; });
peerSearch.addEventListener("keydown", event => {
  if (!picking || picking.composing || event.isComposing || event.keyCode === 229) return;
  if (event.key === "Escape") {
    event.preventDefault();
    if (!picking.sending) closePeerPicker();
    return;
  }
  if (event.key === "Enter") { event.preventDefault(); confirmPeer(picking.selected); }
  if (event.key === "ArrowUp" || event.key === "ArrowDown") {
    event.preventDefault();
    const options = [...peerOptions.children], i = options.indexOf(picking.selected);
    if (!options.length) return;
    const next = i < 0 ? (event.key === "ArrowDown" ? 0 : options.length - 1) : (i + (event.key === "ArrowDown" ? 1 : -1) + options.length) % options.length;
    picking.reselect = false;
    peerStatus.textContent = "";
    selectPeer(options[next], true);
  }
});
mentionPicker.addEventListener("mousedown", event => {
  if (event.target !== peerSearch) event.preventDefault();
});
document.addEventListener("pointerdown", event => {
  if (!mentionPicker.open || mentionPicker.contains(event.target) || picking?.sending) return;
  closePeerPicker();
}, true);
mentionPicker.addEventListener("cancel", event => { if (picking?.composing || picking?.sending) event.preventDefault(); });
function finishPicker() {
  const state = picking;
  if (!state || mentionPicker.open) return;
  picking = null;
  state.pane.element.querySelector(".insert-agent")?.removeAttribute("aria-busy");
  state.resize?.disconnect();
  state.cursor?.dispose();
  state.scroll?.dispose();
  if (state.socket) {
    state.socket.removeEventListener("open", state.onOpen);
    state.socket.removeEventListener("close", state.disconnect);
    if (state.socket.readyState === WebSocket.OPEN) state.socket.send(JSON.stringify({type:"mention-picker",open:false}));
  }
  const {pane} = state;
  if (state.handledFocus) return;
  if (pane.generation === state.generation && pane.view?.agent.online && !pane.element.hidden && !pane.surface.hidden &&
      !isDialogOpen()) {
    if (state.composer?.isConnected) state.composer.focus();
    else focusTerminalInput(pane);
  }
}
mentionPicker.addEventListener("close", finishPicker);
window.addEventListener("resize", positionPeers);
document.addEventListener("scroll", event => { if (!mentionPicker.contains(event.target)) positionPeers(); }, true);

export { applyMentionShortcut, composerTarget, finishPicker, labelMentionButton, mentionChord, mentionPicker, openPeers, picking, renderPeers, showPeers };
