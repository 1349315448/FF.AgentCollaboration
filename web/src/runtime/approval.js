import { request } from "../services/api";
import { engineCapabilities } from "./create.js";
import { byId } from "./dom.js";
import { paneAction, windowRoute } from "./pane.js";

export function labelApproval(pane) {
  const agent = pane.agent, profile = pane.approvalProfile;
  let label = agent.approval === "auto" ? "自动审批" : agent.approval === "ask" ? "需要审批" : "引擎默认";
  if (!agent.approval && agent.mode && agent.engine !== "copilot")
    label = profile?.modes.find(choice => choice.id === agent.mode)?.label || (agent.mode === "skip-permissions" ? "完全放行" : agent.mode);
  const nativeAgy = agent.engine === "antigravity" && pane.view?.effectiveTerminalMode !== "platform";
  const output = pane.element.querySelector(".approval-current"), text = (nativeAgy ? "启动设置：" : "当前模式：") + label;
  if (output.textContent !== text) output.textContent = text;
}

export async function chooseApproval(pane) {
  const agent = pane.agent, generation = agent.online ? pane.generation : null;
  const platform = pane.view?.effectiveTerminalMode === "platform";
  const nativeSession = agent.engine === "antigravity" && agent.online && !platform;
  const profile = (await engineCapabilities())[agent.engine];
  const policy = profile?.startupApproval;
  if (!policy) throw new Error("此引擎的审批权限由原生 CLI 管理");
  const dialog = byId("approval-dialog"), choice = byId("approval-choice");
  if (dialog.open) return;
  pane.approvalProfile = profile;
  byId("approval-title").textContent = "@" + agent.name + " · 切换审批";
  const skip = choice.querySelector('[value="skip-permissions"]');
  skip.disabled = skip.hidden = agent.engine !== "antigravity" || platform || agent.terminalMode === "platform";
  choice.value = agent.approval || (agent.mode === "skip-permissions" && !skip.disabled ? agent.mode : agent.mode === policy.auto ? "auto" : "ask");
  choice.onchange = () => {
    byId("approval-detail").textContent = choice.value === "skip-permissions" ? "此 Agent 启动时将跳过原生工具确认，包括文件修改与命令执行。" :
      choice.value === "auto" ? policy.description : "需要授权时，由原生 CLI 按当前规则向你询问。";
  };
  choice.onchange();
  byId("native-approval").hidden = !nativeSession;
  byId("save-approval").hidden = !nativeSession;
  byId("approval-restart-note").textContent = platform ? "所选策略立即应用于当前平台终端。" : nativeSession ? "重启此终端会中断当前工作并恢复原会话。当前原生模式可在终端右下角查看，用 Shift+Tab 切换。" : agent.online ?
    "重启后继续原会话。当前执行会中断，未发送的输入会清空。" : "将按所选权限打开这个 Agent 的终端。";
  byId("apply-approval").textContent = platform ? "立即应用" : agent.online ? "重启并应用" : "启动并应用";
  dialog.returnValue = "";
  dialog.addEventListener("close", () => {
    if (nativeSession && dialog.returnValue === "native") {
      paneAction(pane, () => request(windowRoute(pane) + "/approval", {method:"POST", body:{terminal:generation}}));
      return;
    }
    if (!["apply","save"].includes(dialog.returnValue)) return;
    paneAction(pane, () => request(windowRoute(pane) + "/approval", {
      method:"PUT", body:{terminal:generation, approval:choice.value, restart:nativeSession && dialog.returnValue==="apply"}
    }));
  }, {once:true});
  dialog.showModal();
  choice.focus();
}
