import { isDialogOpen, selectedProject } from "../store/workbenchStore";
import { request } from "../services/api";
import { selectedEngine } from "./create.js";
import { byId } from "./dom.js";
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
  const {quota, error, loading} = quotas.get(key);
  const entry = {quota, error, loading};
  publishEngineQuota(key, entry);
  if (isDialogOpen("new-dialog") && quotaKey(selectedEngine(), selectedProject) === key) {
    const {value, title, details} = quotaPresentation(entry, engine, byId("agent-model").value);
    const info = byId("engine-quota");
    info.textContent = value === "—" ? details.split("\n")[0] : "剩余 " + value;
    info.title = title;
    byId("refresh-quota").disabled = loading;
  }
}

export { loadQuota, quotas };
