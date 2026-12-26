import { onPageRetired } from "../services/workbenchPage";
import { mobileSurfaceCommand } from "../store/layoutActivity";
import { request } from "../services/api";
import { confirmAction } from "../services/feedback";
import { openCreate } from "./create.js";
import { byId, feedback, setBusy } from "./dom.js";
import { openFolders, openProjectFolders } from "./folders.js";
import { panes } from "../services/terminalRegistry";
import { focusAgent, readLayout } from "./layout.js";
import { openPaneSessions } from "./session-history.js";
import { chatReads, navigation, projectKey } from "../services/navigation";
import { flushSync } from "react-dom";
import { pinVoiceProject, layout, publishFrame, selectedTopicId, setTopic, setTopicSwitching, snapshot, switchingTopic } from "../store/workbenchStore";
import { refresh, refreshing, render } from "./workbench.js";

let editingTopicId;
const mobileProjects = matchMedia("(width < 900px)");
let activeProjectKey;
let projectSelection = Promise.resolve();
function shortProjectName(path) {
  if (!path) return "";
  return path.replace(/[/\\]+$/, "").split(/[/\\]/).pop() || path;
}
function focusChatSurface() {
  navigation.showWorkspaceSurface("chat");
  mobileSurfaceCommand.request("chat");
}
function selectProject(path, knowledgeMode) {
  const version = ++selectionVersion;
  pendingTopicId = undefined;
  const current = () => version === selectionVersion;
  const stage = byId("workspace-stage");
  const indicator = byId("navigation-loading");
  clearTimeout(loadingTimer);
  feedback("connection-error");
  if (stage) {
    stage.setAttribute("aria-busy", "true");
    stage.inert = true;
  }
  setTopicSwitching(true);
  flushSync(publishFrame);
  if (indicator) {
    indicator.dataset.mode = "group";
    const target = byId("navigation-target");
    if (target) target.textContent = "正在切换到项目「" + shortProjectName(path) + "」";
    indicator.hidden = false;
  }
  return changeProject(() => request("/project", {method:"PUT", body:{path,knowledgeMode}})).then(() => {
    if (current()) focusChatSurface();
  }).catch(error => {
    if (current()) feedback("connection-error", error?.message || "切换项目失败，请重试。");
  }).finally(() => {
    if (current()) endNavigation();
  });
}

function queueSelection(action) {
  const change = projectSelection.then(action);
  projectSelection = change.catch(() => {});
  return change;
}

function changeProject(action) {
  pinVoiceProject();
  return queueSelection(async () => {
    await action();
    await refreshing;
    await refresh();
    if (mobileProjects.matches) collapseProjects(true);
  });
}

function projectTab(path) {
  const tabs = byId("project-tabs");
  if (!tabs) return undefined;
  const key = projectKey(path);
  return Array.from(tabs.querySelectorAll(".project-button")).find(row => row.dataset.key === key);
}

function selectedTopic() { return snapshot?.topics.find(topic => topic.id === selectedTopicId); }

function topicPreference(key, value) {
  try {
    if (value === undefined) return localStorage.getItem("lx.agent.workbench." + key);
    localStorage.setItem("lx.agent.workbench." + key, value);
  } catch { /* 存储不可用时仅在本页保留布局。 */ }
}

function applyTopic(topic) {
  setTopic(topic?.id, readLayout(topic));
  if (topic) topicPreference("selectedTopic." + projectKey(topic.project), topic.id);
}

let selectionVersion = 0;
let pendingTopicId;
let loadingTimer;

function endNavigation() {
  clearTimeout(loadingTimer);
  byId("navigation-loading").hidden = true;
  byId("workspace-stage").inert = false;
  byId("workspace-stage").removeAttribute("aria-busy");
  pendingTopicId = undefined;
  if (switchingTopic) {
    setTopicSwitching(false);
    flushSync(publishFrame);
  }
}
onPageRetired(() => { selectionVersion++; endNavigation(); });

// 切换仅接受当前快照中的已登记小组。导航版本、目标和首次聊天读取都必须仍一致。
async function voiceTopic(id,signal) {
  const target = snapshot?.topics.find(t=>t.id===id && t.status==="active");
  if (!target || !snapshot.projects.includes(target.project) || signal.aborted || document.hidden) return false;
  const version = ++selectionVersion;
  const current = () => version===selectionVersion && !signal.aborted && !document.hidden;
  const selected = () => current() && selectedTopicId===id && snapshot.project===target.project &&
    snapshot.timelineTopic===id && selectedTopic()?.status==="active";
  await queueSelection(async () => {
    if (!current()) return;
    endNavigation();
    pinVoiceProject(target.project);
    applyTopic(target);
    if (mobileProjects.matches) collapseProjects(true);
    focusChatSurface();
  });
  if (!current()) return false;
  await refreshing;
  if (!current()) return false;
  const data = await refresh();
  if (!data || !selected()) return false;
  await new Promise(requestAnimationFrame);
  const read = chatReads.get(id);
  if (!read || !await read.settle()) return false;
  await new Promise(requestAnimationFrame);
  return selected() && chatReads.get(id)===read && !document.querySelector("dialog:modal") &&
    document.getElementById("group-chat-input")?.getClientRects().length>0;
}

function switchTopic(id, agentId) {
  const topic = snapshot.topics.find(t => t.id === id);
  if (!topic) return Promise.resolve();
  const version = ++selectionVersion;
  const current = () => version === selectionVersion;
  const stage = byId("workspace-stage");
  const targetProject = projectKey(topic.project);
  const groupSwitch = switchingTopic || selectedTopicId !== id || targetProject !== activeProjectKey;
  clearTimeout(loadingTimer);
  const indicator = byId("navigation-loading");
  indicator.hidden = true;
  if (!groupSwitch && !agentId) { endNavigation(); return Promise.resolve(); }
  pendingTopicId = groupSwitch ? id : undefined;
  const agent = agentId && panes.get(agentId)?.agent;
  stage.setAttribute("aria-busy","true");
  stage.inert = groupSwitch;
  if (groupSwitch) {
    setTopicSwitching(true);
    flushSync(publishFrame);
  }
  indicator.dataset.mode = groupSwitch ? "group" : "agent";
  byId("navigation-target").textContent = groupSwitch ? "正在切换到「" + topic.name + "」" : "正在切换到 @" + (agent?.name ?? "");
  loadingTimer = setTimeout(() => { if (current()) indicator.hidden = false; }, 150);
  let content;
  return queueSelection(async () => {
    if (!current()) return;
    if (targetProject !== activeProjectKey) {
      pinVoiceProject();
      await request("/project", {method:"PUT", body:{path:topic.project}});
      await refreshing;
      await refresh();
      if (!current()) return;
    }
    if (targetProject !== activeProjectKey || !snapshot.topics.some(t=>t.id===id))
      throw new Error("未能切换到「" + topic.name + "」，请重试。");
    if (selectedTopicId !== id) {
      applyTopic(topic);
      render();
    }
    if (snapshot.timelineTopic !== id) content = refresh();
    if (mobileProjects.matches) collapseProjects(true);
    if (groupSwitch) return;
    if (agentId) toggleAgent(agentId);
  }).then(async () => {
    // An in-flight snapshot for the old topic can finish before the selected topic's snapshot.
    // Wait outside the project write queue so a newer selection can take over immediately.
    await content;
    if (content && current() && snapshot.timelineTopic !== id && refreshing) await refreshing;
    if (groupSwitch && current()) await chatReads.get(id)?.initial;
    if (groupSwitch && current() && !agentId) focusChatSurface();
  }).catch(error => {
    if (current()) feedback("connection-error", error?.message || "切换小组失败，请重试。");
  }).finally(() => {
    if (!current()) return;
    endNavigation();
    if (groupSwitch && selectedTopicId !== id) render();
  }).then(() => {
    if (groupSwitch && current() && selectedTopicId === id && agentId) focusAgent(agentId);
  });
}

function renderTopics() {
  const key = snapshot.project ? projectKey(snapshot.project) : null;
  const topics = snapshot.topics.filter(t => projectKey(t.project) === key);
  let preferred = selectedTopicId;
  if (key !== activeProjectKey) {
    preferred = topicPreference("selectedTopic." + key) ?? topicPreference("selectedTopic");
    activeProjectKey = key;
    if (key) topicPreference("selectedProject", snapshot.project);
  }
  // An older project write may finish while a newer destination is queued.
  const pending = topics.find(t => t.id === pendingTopicId);
  if (pendingTopicId && !pending) {
    flushSync(publishFrame);
    return;
  }
  const topic = pending ?? topics.find(t => t.id === preferred) ?? topics.find(t => t.status === "active") ?? topics[0];
  if (topic?.id !== selectedTopicId || !layout) applyTopic(topic);
  flushSync(publishFrame);
}

function openTopicDialog(topic, project = snapshot.project) {
  editingTopicId = topic?.id;
  byId("topic-name").value = topic?.name || "";
  byId("topic-goal").value = topic?.goal || "";
  byId("topic-project").textContent = topic?.project || project;
  byId("topic-project").disabled = !!topic;
  byId("topic-title").textContent = topic ? "编辑小组" : "创建小组";
  byId("topic-submit").textContent = topic ? "保存" : "创建小组";
  feedback("topic-error");
  byId("topic-dialog").showModal();
  if (topic) byId("topic-name").select();
}

function collapseProjects(collapsed) {
  const button = byId("project-collapse");
  if (!button) return;
  byId("topic-shell").dataset.collapsed = String(collapsed);
  button.setAttribute("aria-expanded", String(!collapsed));
  button.title = collapsed ? "展开项目栏" : "收起项目栏";
  button.setAttribute("aria-label", button.title);
}

async function removeProject(path) {
  if (!path || !await confirmAction("从工作台移除这个项目？\n" + path + "\n文件、小组和 Agent 会话会保留。", {confirmLabel:"移除", danger:true})) return;
  changeProject(() => request("/project?" + new URLSearchParams({path}), {method:"DELETE"}))
    .catch(error => feedback("connection-error", error.message));
}

async function archiveTopic(id) {
    const topic = snapshot.topics.find(t=>t.id===id);
    try {
      const archiving = topic.status !== "finished";
      await request("/topics/" + topic.id + (archiving ? "/finish" : "/reopen"), { method: "POST" });
      await refresh();
      if (archiving) feedback("mention-notice","Agent 已释放");
    } catch (e) { feedback("connection-error", e.message); }
}

async function removeTopic(id) {
  const topic = snapshot.topics.find(t => t.id === id);
  if (topic?.status !== "finished" || !await confirmAction(`删除已归档的小组「${topic.name}」？\n该小组会从工作台移除，终端会关闭。原生会话和归档文件会保留。`, {confirmLabel:"删除", danger:true})) return;
  try {
    await request("/topics/" + id, {method:"DELETE"});
    await refreshing;
    await refresh();
  } catch (error) { feedback("connection-error", error.message); }
}

function toggleAgent(id) {
  const pane=panes.get(id);
  if (!pane) return;
  if (layout.workspaceMode!=="tiles" ||
      pane.element.dataset.collapsed==="true" || !pane.element.getClientRects().length) return focusAgent(id);
  if (layout.activeWindowId!==id) return focusAgent(id);
  pane.element.querySelector(".toggle-collapse").click();
}

function attachTopicControls() {
  const initial = () => collapseProjects(mobileProjects.matches || topicPreference("projectRailCollapsed") === "true");
  initial();
  mobileProjects.addEventListener("change", initial);
  navigation.toggleRail = () => {
    const collapsed = byId("topic-shell").dataset.collapsed !== "true";
    collapseProjects(collapsed);
    if (!mobileProjects.matches) topicPreference("projectRailCollapsed", String(collapsed));
  };
  Object.assign(navigation, {
    selectProject:path=>selectProject(path).catch(error=>feedback("connection-error",error.message)),
    addProject:()=>openProjectFolders(snapshot?.project),
    voiceTopic,
    switchTopic:id=>switchTopic(id).catch(error=>feedback("connection-error",error.message)),
    removeProject, editTopic:id=>openTopicDialog(snapshot.topics.find(t=>t.id===id)),
    addTopic:path=>openTopicDialog(null,path), addAgent:openCreate, archiveTopic, removeTopic,
    selectAgent:(topic,id)=>switchTopic(topic,id).catch(error=>feedback("connection-error",error.message)),
    configureAgent:id=>{
      const pane = panes.get(id);
      if (pane) openPaneSessions(pane, "basic");
    },
    powerAgent:id=>panes.get(id)?.togglePower(),
    showAgentHistory:id=>{const pane=panes.get(id); if (pane) openPaneSessions(pane);},
    removeAgent:id=>panes.get(id)?.removeAgent(),
  });
  byId("topic-project").onclick = () => openFolders(byId("topic-project").textContent, path => {
    byId("topic-project").textContent = path;
  });
  byId("topic-form").onsubmit = async event => {
    event.preventDefault();
    const dialog = byId("topic-dialog");
    if (dialog.dataset.busy === "true") return;
    const edit = editingTopicId;
    setBusy(dialog, true);
    try {
      const body = {name: byId("topic-name").value, goal: byId("topic-goal").value, project: byId("topic-project").textContent};
      const topic = await request(edit ? "/topics/" + edit : "/topics", {method: edit ? "PUT" : "POST", body});
      dialog.close();
      await refreshing;
      await refresh();
      if (!edit) {
        if (projectKey(topic.project) !== activeProjectKey) await selectProject(topic.project);
        applyTopic(topic);
        render();
        openCreate();
      }
    } catch (e) { feedback("topic-error", e.message); }
    finally { setBusy(dialog, false); }
  };
}

export { activeProjectKey, attachTopicControls, openTopicDialog, projectTab, renderTopics, selectProject, selectedTopic };
