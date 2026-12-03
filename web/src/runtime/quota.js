import { isDialogOpen, selectedProject } from "../store/workbenchStore";
import { request } from "../services/api";
import { selectedEngine } from "./create.js";
import { byId } from "./dom.js";
import { panes } from "../services/terminalRegistry";
import { publishEngineQuota, quotaKey } from "../services/engineQuota";
import { quotaPresentation } from "./quotaWindows.js";

const quotas = new Map();

function loadQuota(engine, refresh = false, project = selectedProject) {
  const key = quotaKey(engine, project);
  let entry = quotas.get(key);
  if (!entry?.loading && (refresh || !entry || Date.now() - entry.loadedAt >= 300_000)) {
    entry = { loading: true, quota: entry?.quota };
    quotas.set(key, entry);
    const query = new URLSearchParams();
    if (refresh) query.set("refresh","1");
    if ((engine === "dsh" || engine === "claude") && project) query.set("project",project);
    request("/quota/" + engine + (query.size ? "?" + query : "")).then(quota => {
      entry.quota = quota;
    }, error => {
      entry.error = error.message;
      entry.quota = undefined;
    }).finally(() => {
      entry.loading = false;
      entry.loadedAt = Date.now();
      renderQuota(engine, key);
    });
  }
  renderQuota(engine, key);
}

function renderQuota(engine, key) {
  const entry = quotas.get(key);
  const {value, title, details} = quotaPresentation(entry, engine);
  publishEngineQuota(key, value, title, entry.loading);
  for (const pane of panes.values()) {
    if (quotaKey(pane.agent.engine, pane.agent.project) !== key) continue;
    const button = pane.element.querySelector(".pane-quota");
    button.disabled = entry.loading;
    button.querySelector(".quota-value").textContent = value;
    button.title = title;
    button.setAttribute("aria-label", value + "，点击刷新额度");
  }
  if (isDialogOpen("new-dialog") && quotaKey(selectedEngine(), selectedProject) === key) {
    const info = byId("engine-quota");
    info.textContent = value === "—" ? details.split("\n")[0] : "剩余 " + value;
    info.title = title;
    byId("refresh-quota").disabled = entry.loading;
  }
}

export { loadQuota, quotas };
