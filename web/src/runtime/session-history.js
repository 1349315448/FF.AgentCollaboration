import { usesCodexPolicy, codexChoices } from "../services/approvalChoices";
import { configureAgent } from "../store/agentActivity";
import { request } from "../services/api";
import { engineCapabilities, terminalModes } from "./create.js";
import { checkAccount, accountReady, openEngineLogin } from "./engine-login.js";
import { beginDialogSave, byId, feedback, node, setBusy } from "./dom.js";
import { toast } from "../services/feedback";
import { focusAgent } from "./layout.js";
import { engineNames, windowRoute } from "./pane.js";
import { panes } from "../services/terminalRegistry";
import { refresh } from "./workbench.js";

let paneSessionRequest, configRequest, catalogRequest;
let configModels = [];
let sessionPane;
let initialModel, initialEffort, configCatalogReady = false;

let showArchivedSessions = false;
let deleteCandidate;

function cancelSessionDelete() {
  deleteCandidate = null;
  byId("session-delete-confirm").hidden = true;
}

function openPaneSessions(pane, tab = "history") {
  sessionPane = pane;
  showArchivedSessions = false;
  const dialog = byId("pane-session-dialog");
  configRequest?.abort();
  const instance = configRequest = new AbortController();
  byId("pane-session-title").textContent = "@" + pane.agent.name + " · Agent 设置";
  byId("rename-name").value = pane.agent.name;
  byId("config-role").value = pane.agent.role ?? "";
  byId("config-auto-start").checked = pane.agent.autoStart === true;
  byId("config-auto-batch").checked = pane.agent.autoBatch !== false;
  const updatePermission = byId("config-platform-update");
  updatePermission.defaultChecked = updatePermission.checked = pane.agent.allowPlatformUpdate === true;
  const engines = byId("config-engine");
  for (const option of engines.options) {option.textContent = engineNames[option.value]; option.disabled = false;}
  engines.value = pane.agent.engine;
  request("/engines", {signal:instance.signal}).then(installed=>{
    if (instance.signal.aborted) return;
    for (const option of engines.options) {
      option.textContent = engineNames[option.value] + (installed[option.value] ? " · 已安装" : " · 未安装");
      option.disabled = !installed[option.value] && option.value !== pane.agent.engine;
    }
  }).catch(()=>{});
  feedback("rename-error");
  updateConfigEngine();
  const context = byId("pane-session-context");
  context.title = context.textContent = engineNames[pane.agent.engine] + " · " + pane.agent.project;
  if(!configureAgent.request(pane.agent.id))return;
  dialog.showModal();
  byId("pane-session-new").hidden = true;
  showConfigTab(tab);
}

function showConfigTab(tab) {
  const history = tab === "history";
  byId("agent-config-basic").hidden = history;
  byId("agent-config-history").hidden = !history;
  for (const button of byId("pane-session-dialog").querySelectorAll("[data-config-tab]"))
    button.setAttribute("aria-selected", String(button.dataset.configTab === tab));
  if (history) loadDrawerHistory();
  else {paneSessionRequest?.abort(); byId("rename-name").focus();}
}

function configPayload() {
  const engine = byId("config-engine").value;
  const fields = {name:byId("rename-name").value, role:byId("config-role").value, engine,
    autoStart:byId("config-auto-start").checked, autoBatch:byId("config-auto-batch").checked};
  const updatePermission = byId("config-platform-update");
  const selectedMode=byId("config-terminal-mode").value;
  if (selectedMode) fields.terminalMode=selectedMode;
  if (updatePermission.checked !== updatePermission.defaultChecked) fields.allowPlatformUpdate = updatePermission.checked;
  if (configCatalogReady && !byId("config-model").disabled && !byId("config-model-fields").hidden) {
    const model = byId("config-model").value || null, effort = byId("config-effort").value || null;
    if (engine !== sessionPane.agent.engine || model !== initialModel || effort !== initialEffort)
      Object.assign(fields, {model, effort, updateModel:true});
  }
  if (engine !== sessionPane.agent.engine)
    for (const field of ["mode", "approval"]) fields[field] = byId("config-"+field).value || null;
  return fields;
}

function setConfigSelectLoading(select, loading, loadingText, idleText) {
  const field = select.closest(".field");
  if (loading) {
    select.replaceChildren(new Option(loadingText, ""));
    select.disabled = true;
    select.setAttribute("aria-busy", "true");
    field?.setAttribute("data-loading", "true");
  } else {
    select.removeAttribute("aria-busy");
    field?.removeAttribute("data-loading");
    if (idleText != null) select.replaceChildren(new Option(idleText, ""));
  }
}

function configEfforts() {
  const effort = byId("config-effort");
  setConfigSelectLoading(effort, false);
  const choice=byId("config-model").value;
  const model=configModels.find(m=>choice ? m.id===choice : m.isDefault);
  const items=model?.effortOptions?.length
    ? model.effortOptions.map(e=>new Option(e.name||e.value,e.value))
    : (model?.efforts??[]).map(e=>new Option(e,e));
  effort.replaceChildren(new Option("跟随模型默认",""),...items);
  effort.disabled = false;
}

async function loadConfigModels(agent, engine, changed, signal) {
  if (!changed && agent.online && sessionPane.view?.effectiveTerminalMode === "platform") {
    try {
      const live = await request("/windows/" + agent.id + "/platform-options", { signal });
      if (signal.aborted) return null;
      if (Array.isArray(live?.models) && live.models.length > 0) {
        const effortOptions = Array.isArray(live.efforts) ? live.efforts : [];
        const effortValues = effortOptions.map(e => e.value);
        return {
          models: live.models.map(item => ({
            id: item.value,
            name: item.name || item.value,
            group: item.group || null,
            isDefault: item.value === live.currentModel,
            efforts: effortValues,
            effortOptions
          })),
          currentModel: live.currentModel ?? agent.model ?? null,
          currentEffort: live.currentEffort ?? agent.effort ?? null
        };
      }
    } catch {
      if (signal.aborted) return null;
      // 平台终端尚未上报或刚离线时回退到引擎目录查询。
    }
  }
  const models = await request("/models/" + engine + "?" + new URLSearchParams({ project: agent.project }), { signal });
  return signal.aborted ? null : { models, currentModel: agent.model ?? null, currentEffort: agent.effort ?? null };
}

async function updateConfigEngine() {
  catalogRequest?.abort();
  const controller = catalogRequest = new AbortController();
  const engine = byId("config-engine").value;
  const {agent} = sessionPane;
  const changed = engine !== agent.engine;
  byId("config-terminal-mode").replaceChildren();
  byId("config-terminal-status").textContent=changed ? "" : sessionPane.view?.terminalFallbackReason ??
    ({platform:"正在使用平台终端",native:"正在使用原生终端"}[sessionPane.view?.effectiveTerminalMode] ?? "");
  byId("config-launch-fields").hidden = false;
  const modelField = byId("config-model");
  const effortField = byId("config-effort");
  byId("config-save").textContent = changed && agent.online ? "保存并重启终端" : "保存";
  byId("config-effect").textContent = changed && agent.online ? "切换引擎将重启当前终端" : "修改的模型和档位仅在下次启动时指定，之后跟随原生会话";
  byId("config-session-effect").textContent = agent.online ? "新建或切换会话将打开所选对话" : "下次打开时进入所选会话";
  const status=byId("config-catalog-status");
  configModels=[];
  configCatalogReady=false;
  byId("config-mode").replaceChildren(new Option("跟随引擎默认",""));
  setConfigSelectLoading(modelField, true, "正在加载模型列表…");
  setConfigSelectLoading(effortField, true, "正在加载推理档位…");
  byId("config-approval").value="";
  status.textContent="正在读取引擎选项…";
  try {
    const caps=(await engineCapabilities())[engine];
    if (controller.signal.aborted) return;
    const terminalField=byId("config-terminal-mode");
    terminalModes(terminalField,caps,engine,changed ? null : agent.terminalMode);
    const effects=()=>{
      if (byId("pane-session-dialog").dataset.busy === "true") return;
      const restart=agent.online && (changed || terminalField.value!==(agent.terminalMode ?? caps?.defaultTerminalMode ?? (engine==="dsh"?"platform":"native")));
      byId("config-save").textContent=restart ? "保存并重启终端" : "保存";
      byId("config-effect").textContent=restart ? "保存将使用原会话重新打开终端" :
        sessionPane.view?.effectiveTerminalMode==="platform" ? "模型、档位和会话在当前平台终端生效" : "模型和档位在下次启动时生效";
    };
    terminalField.onchange=effects;
    effects();
    byId("config-retry-platform").hidden=changed || !sessionPane.view?.terminalFallbackReason;
    const codex = usesCodexPolicy(engine);
    const choices = codex ? codexChoices : [["ask","需要审批"],["auto","自动审批"]];
    byId("config-approval").replaceChildren(new Option("跟随引擎默认",""), ...choices.map(([value,label])=>new Option(label,value)));
    byId("config-approval-hint").hidden = !codex;
    byId("config-approval").closest("label").hidden=!changed || !caps?.startupApproval;
    for(const mode of caps?.modes??[]) byId("config-mode").add(new Option(mode.label,mode.id));
    byId("config-mode").closest("label").hidden=codex || !changed || !caps?.modes?.length;
    byId("config-model-fields").hidden = caps?.models === false;
    const loaded=caps?.models===false ? {models:[],currentModel:null,currentEffort:null} : await loadConfigModels(agent, engine, changed, controller.signal);
    if(controller.signal.aborted || !loaded) return;
    const models=loaded.models;
    configModels=models;
    setConfigSelectLoading(modelField, false, "", "跟随引擎默认");
    const groups=new Map();
    for(const m of models) {
      const option=new Option(m.name,m.id);
      if (m.group) {
        let group=groups.get(m.group);
        if (!group) {
          group=document.createElement("optgroup");
          group.label=m.group;
          groups.set(m.group,group);
          modelField.append(group);
        }
        group.append(option);
      } else {
        modelField.add(option);
      }
    }
    const activeModel = changed ? "" : (loaded.currentModel ?? "");
    const activeEffort = changed ? "" : (loaded.currentEffort ?? "");
    if (!changed && activeModel && !models.some(model=>model.id===activeModel))
      modelField.add(new Option(activeModel, activeModel));
    modelField.value = activeModel;
    configEfforts();
    if (!changed && activeEffort) {
      if (![...effortField.options].some(option=>option.value===activeEffort))
        effortField.add(new Option(activeEffort, activeEffort));
      effortField.value = activeEffort;
    }
    initialModel = modelField.value || null;
    initialEffort = effortField.value || null;
    configCatalogReady = true;
    modelField.disabled = false;
    status.textContent="";
  } catch(error){
    if(!controller.signal.aborted) {
      configCatalogReady = false;
      setConfigSelectLoading(modelField, false, "", "跟随引擎默认");
      setConfigSelectLoading(effortField, false, "", "跟随模型默认");
      const current = sessionPane.agent;
      if (!changed && current.model) {
        modelField.add(new Option(current.model, current.model));
        modelField.value = current.model;
      }
      if (!changed && current.effort) {
        effortField.add(new Option(current.effort, current.effort));
        effortField.value = current.effort;
      }
      modelField.disabled = true;
      effortField.disabled = true;
      status.textContent=error.message;
    }
  }
}

async function loadDrawerHistory() {
  paneSessionRequest?.abort();
  const controller = new AbortController();
  paneSessionRequest = controller;
  const {project} = sessionPane.agent;
  const engine = byId("config-engine").value;
  const archived = showArchivedSessions;
  const list = byId("pane-history"), status = byId("pane-session-status");
  cancelSessionDelete();
  feedback("pane-session-error");
  list.replaceChildren();
  status.textContent = "正在读取…";
  byId("pane-session-new").hidden = true;
  for (const tab of byId("pane-session-dialog").querySelectorAll("[data-history]"))
    tab.setAttribute("aria-pressed", String((tab.dataset.history === "archived") === archived));
  try {
    const account = await checkAccount(engine, project, controller.signal);
    if (controller.signal.aborted) return;
    if (!accountReady(account)) {
      status.textContent = account.status === "signed-out" ? "请先登录以选择会话 " : "暂时无法确认登录状态 ";
      const login = node("button", "button compact", "打开登录终端");
      login.type = "button";
      login.onclick = async () => { if (await openEngineLogin(engine, project) && !controller.signal.aborted) loadDrawerHistory(); };
      status.append(login);
      return;
    }
    const params = new URLSearchParams({project, archived, includeBound:true});
    const capabilities = await engineCapabilities();
    const actionsAllowed = capabilities[engine]?.sessionActions ?? ["new", "resume", "archive", "restore", "delete"];
    if (controller.signal.aborted) return;
    byId("pane-session-new").hidden = !actionsAllowed.includes("new");
    const sessions = await request("/sessions/" + engine + "?" + params, {signal:controller.signal});
    if (controller.signal.aborted) return;
    status.textContent = sessions.length ? "" : archived ? "暂无已归档会话" : "当前项目暂无历史会话";
    for (const session of sessions) {
      const row = node("li", "session-entry");
      const name = node("strong", "session-name", session.name);
      name.title = session.id;
      const date = new Date(session.updatedAt ?? "");
      const meta = [Number.isNaN(date.getTime()) ? null : date.toLocaleString(), session.mayBeInUse ? "已绑定或可能正在使用" : null];
      const actions = node("div", "session-actions");
      function add(label, action, style = "text-button") {
        if (!actionsAllowed.includes(action)) return;
        const button = node("button", style, label);
        button.type = "button";
        const ownOfflineSession = action === "resume" && !sessionPane.agent.online && engine === sessionPane.agent.engine && sessionPane.agent.session === session.id;
        button.disabled = session.mayBeInUse && (!ownOfflineSession || session.nativeInUse);
        button.onclick = () => {
          if (action === "delete") {
            deleteCandidate = session;
            byId("session-delete-name").textContent = session.name === session.id ? session.id : session.name + "\n" + session.id;
            byId("session-delete-confirm").hidden = false;
            byId("cancel-session-delete").focus();
          } else runSessionAction(action, session);
        };
        actions.append(button);
      }
      if (!archived) add("切换", "resume", "button compact");
      add(archived ? "还原" : "归档", archived ? "restore" : "archive");
      add("删除", "delete", "text-button delete-session");
      row.append(name, node("small", "session-meta", meta.filter(Boolean).join(" · ")), actions);
      list.append(row);
    }
  } catch (error) {
    if (!controller.signal.aborted) {
      status.textContent = "";
      feedback("pane-session-error", error.message);
    }
  }
}

async function runSessionAction(action, session) {
  const dialog = byId("pane-session-dialog");
  if (!dialog.open || dialog.dataset.busy === "true") return;
  const pane = sessionPane;
  paneSessionRequest?.abort();
  cancelSessionDelete();
  feedback("pane-session-error");
  setBusy(dialog, true);
  const controls = dialog.querySelectorAll(".new-agent-tabs,.session-tools,.session-scroll,.dialog-footer");
  controls.forEach(element => element.inert = true);
  try {
    if (action === "new" || action === "resume") {
      if (!byId("rename-name").value.trim()) { showConfigTab("basic"); byId("rename-name").reportValidity(); return; }
      await request(windowRoute(pane) + "/config", {method:"PUT", body:{...configPayload(), sessionMode:action, sessionId:session?.id}});
      dialog.close();
      await refresh();
      if (panes.has(pane.agent.id)) focusAgent(pane.agent.id);
    } else {
      const result = await request(windowRoute(pane) + "/history/" + action, {method:"POST", body:{session:session.id, archived:showArchivedSessions, engine:byId("config-engine").value}});
      await loadDrawerHistory();
      if (result?.warning) feedback("pane-session-error", result.warning);
    }
  } catch (error) {
    await loadDrawerHistory();
    feedback("pane-session-error", error.message);
  } finally {
    setBusy(dialog, false);
    controls.forEach(element => element.inert = false);
  }
}

for (const tab of byId("pane-session-dialog").querySelectorAll("[data-history]")) {
  tab.onclick = () => { showArchivedSessions = tab.dataset.history === "archived"; loadDrawerHistory(); };
}
for (const tab of byId("pane-session-dialog").querySelectorAll("[data-config-tab]"))
  tab.onclick = () => showConfigTab(tab.dataset.configTab);
byId("config-model").onchange = configEfforts;
byId("config-retry-platform").onclick=async()=>{
  const dialog=byId("pane-session-dialog");
  if (dialog.dataset.busy==="true") return;
  const pane=sessionPane;
  const body={...configPayload(),terminalMode:"platform",retryPlatform:true};
  const end=beginDialogSave(dialog,byId("config-retry-platform"),"正在重试…");
  feedback("rename-error");
  try {
    await request(windowRoute(pane)+"/config",{method:"PUT",body});
    dialog.close(); await refresh();
  } catch(error) { feedback("rename-error",error.message); }
  finally { end(); }
};
byId("config-engine").onchange = updateConfigEngine;
byId("agent-config-basic").onsubmit = async e => {
  e.preventDefault();
  const dialog=byId("pane-session-dialog");
  if (dialog.dataset.busy === "true") return;
  const body = configPayload(), button = byId("config-save");
  const restarting = button.textContent === "保存并重启终端";
  const end = beginDialogSave(dialog, button, restarting ? "正在保存并重启…" : "正在保存…");
  feedback("rename-error");
  try {
    await request(windowRoute(sessionPane)+"/config",{method:"PUT",body});
    dialog.close();
    toast(restarting ? "已保存并重启终端" : "已保存 Agent 设置", "success");
    void refresh();
  } catch(error){feedback("rename-error",error.message);}
  finally {end();}
};
byId("pane-session-dialog").addEventListener("close", () => { configRequest?.abort();catalogRequest?.abort();paneSessionRequest?.abort(); cancelSessionDelete(); });
byId("pane-session-reload").onclick = loadDrawerHistory;
byId("pane-session-new").onclick = () => runSessionAction("new");
byId("cancel-session-delete").onclick = cancelSessionDelete;
byId("confirm-session-delete").onclick = () => { if (deleteCandidate) runSessionAction("delete", deleteCandidate); };

export { openPaneSessions };
