import { openWorkbenchSocket } from "../services/workbenchPage";
import { accountReady, checkAccount, checkDshCredentials, engineNames, saveDshCredentials } from "../services/engines";
import { byId, feedback } from "./dom.js";
import { subscribeTheme, terminalTheme } from "../services/theme";
import { terminalFont } from "../services/terminalFont";

export { accountReady, checkAccount };

const dshSourceLabels = {
  credentials: "~/.dsh/.credentials.yaml",
  env: "系统环境变量",
  "project-dotenv": "项目 .env",
  "home-dotenv": "~/.dsh/.env"
};

export function openDshCredentialsDialog(project, options = {}) {
  const dialog = byId("dsh-credentials-dialog");
  if (!dialog || dialog.open) return Promise.resolve(false);
  const form = byId("dsh-credentials-form");
  const input = byId("dsh-api-key-input");
  const toggle = byId("dsh-toggle-key-visibility");
  const current = byId("dsh-credentials-current");
  const intro = byId("dsh-credentials-intro");
  const save = byId("dsh-credentials-save");
  input.value = "";
  input.type = "password";
  toggle.textContent = "显示";
  save.disabled = false;
  save.textContent = "保存密钥";
  feedback("dsh-credentials-error");
  intro.textContent = options.autoPrompt
    ? "检测到当前 DeepSeek Harness（dsh）尚未配置 API Key，请先配置 DEEPSEEK_API_KEY；密钥仅保存在本机 .credentials.yaml，保存后自动热加载生效。"
    : "DeepSeek Harness（dsh）需要有效的 DEEPSEEK_API_KEY 才能调用模型。密钥将仅保存在本机 .credentials.yaml，保存后自动热加载生效。";
  current.textContent = "正在检查本机凭据状态…";
  dialog.showModal();
  input.focus();

  const controller = new AbortController();
  checkDshCredentials(project, controller.signal).then(status => {
    if (controller.signal.aborted) return;
    current.textContent = status.configured
      ? `当前已配置：${status.maskedKey || "已设置"}（来源：${dshSourceLabels[status.source] || status.source}）· 写入路径：${status.credentialsPath}`
      : `当前状态：未检测到 DEEPSEEK_API_KEY · 写入路径：${status.credentialsPath}`;
  }).catch(() => {
    if (!controller.signal.aborted) current.textContent = "未能读取当前凭据状态，保存后将写入 ~/.dsh/.credentials.yaml";
  });

  toggle.onclick = () => {
    const showing = input.type === "text";
    input.type = showing ? "password" : "text";
    toggle.textContent = showing ? "显示" : "隐藏";
  };

  let saved = false;
  const onSubmit = async event => {
    event.preventDefault();
    const apiKey = input.value.trim();
    if (!apiKey) {
      feedback("dsh-credentials-error", "请输入有效的 DeepSeek API Key");
      input.focus();
      return;
    }
    save.disabled = true;
    save.textContent = "正在保存…";
    feedback("dsh-credentials-error");
    try {
      await saveDshCredentials(apiKey);
      saved = true;
      dialog.close();
    } catch (error) {
      feedback("dsh-credentials-error", error.message || "保存密钥失败");
      save.disabled = false;
      save.textContent = "保存密钥";
    }
  };
  form.addEventListener("submit", onSubmit);

  return new Promise(resolve => dialog.addEventListener("close", () => {
    controller.abort();
    form.removeEventListener("submit", onSubmit);
    input.value = "";
    input.type = "password";
    resolve(saved);
  }, {once:true}));
}

export async function ensureDshCredentials(project) {
  try {
    const status = await checkDshCredentials(project);
    if (status?.configured) return true;
    return await openDshCredentialsDialog(project, { autoPrompt: true });
  } catch {
    return false;
  }
}

// 连接仅属于本次登录。退出弹窗时释放 ConPTY，调用方自行展示会话选择。
export function openEngineLogin(engine, project) {
  if (engine === "dsh") return openDshCredentialsDialog(project);
  const dialog = byId("engine-login-dialog");
  if (dialog.open) return Promise.resolve(false);
  const viewport = byId("engine-login-terminal"), status = byId("engine-login-status"), verify = byId("verify-engine-login");
  byId("engine-login-title").textContent = engineNames[engine] + " 登录";
  byId("trae-login-notice").hidden = engine !== "traecli";
  status.textContent = "请在终端完成登录";
  verify.disabled = false;
  dialog.showModal();
  const term = new Terminal({...terminalFont, cursorBlink:true, scrollback:500, theme:terminalTheme()});
  const unsubscribeTheme = subscribeTheme(() => { term.options.theme = terminalTheme(); });
  const fit = new FitAddon.FitAddon();
  term.loadAddon(fit);
  term.open(viewport);
  const url = new URL("/api/engines/" + engine + "/login", location.href);
  url.protocol = location.protocol === "https:" ? "wss:" : "ws:";
  url.search = new URLSearchParams({project}).toString();
  let socket;
  const send = data => { if (socket?.readyState === WebSocket.OPEN) socket.send(data); };
  const resize = () => { fit.fit(); send(JSON.stringify({type:"resize",cols:term.cols,rows:term.rows})); };
  const observer = new ResizeObserver(resize);
  observer.observe(viewport);
  term.onData(data => send(new TextEncoder().encode(data)));
  let confirmed = false;
  const controller = new AbortController();
  document.fonts?.ready.then(() => {
    if (!controller.signal.aborted && dialog.open) resize();
  });
  async function verifyAccount() {
    if (!dialog.open || verify.disabled) return;
    verify.disabled = true;
    status.textContent = "正在检查登录状态…";
    try {
      const account = await checkAccount(engine, project, controller.signal);
      if (controller.signal.aborted) return;
      confirmed = accountReady(account);
      if (confirmed) dialog.close();
      else status.textContent = account.message || (account.status === "signed-out" ? "尚未登录，可完成登录后再次检查" : "暂时无法确认登录状态，可重试");
    } catch (error) { if (!controller.signal.aborted) status.textContent = error.message; }
    finally { if (!controller.signal.aborted) verify.disabled = false; }
  }
  verify.onclick = verifyAccount;
  function connect(provider) {
    if (provider) url.searchParams.set("provider", provider);
    socket = openWorkbenchSocket(url);
    socket.binaryType = "arraybuffer";
    socket.onopen = () => { resize(); term.focus(); };
    socket.onmessage = event => { if (event.data instanceof ArrayBuffer) term.write(new Uint8Array(event.data, 8)); };
    socket.onclose = verifyAccount;
  }
  const providers = byId("zcode-login-providers");
  providers.hidden = engine !== "zcode";
  if (providers.hidden) connect();
  else {
    status.textContent = "选择账号所属平台";
    providers.onclick = event => {
      const choice = event.target.closest("button");
      if (!choice || socket) return;
      providers.hidden = true;
      status.textContent = "请在终端完成登录";
      connect(choice.value);
    };
  }
  return new Promise(resolve => dialog.addEventListener("close", () => {
    controller.abort();
    if (socket) { socket.onclose = null; socket.close(); }
    observer.disconnect();
    unsubscribeTheme();
    term.dispose();
    viewport.replaceChildren();
    resolve(confirmed);
  }, {once:true}));
}
