import { useEffect, useState } from "react";
import { request } from "../../services/api";
import { confirmAction } from "../../services/feedback";
import { useWorkbench } from "../../store/workbenchStore";
import { fullControlWorkbench, pageId } from "../../services/workbenchPage";
import { TopicCacheDialog } from "../chat/TopicCacheDialog";

interface CacheTotals {
  files: number;
  directories: number;
  bytes: number;
  skipped: number;
}

function cacheSize(bytes: number) {
  const units = ["B", "KiB", "MiB", "GiB", "TiB"];
  let unit = 0;
  while (bytes >= 1024 && unit < units.length - 1) {
    bytes /= 1024;
    unit++;
  }
  return `${new Intl.NumberFormat("zh-CN", {maximumFractionDigits: 2}).format(bytes)} ${units[unit]}`;
}

const cacheQuantity = (data: CacheTotals) => `${data.files} 个文件、${data.directories} 个目录（${cacheSize(data.bytes)}）`;
const skippedNotice = (count: number) => count > 0 ? `。另有 ${count} 项暂时无法访问或清理` : "";

export function StorageCleanupSettings() {
  const [cache, setCache] = useState<CacheTotals>();
  const [logTotal, setLogTotal] = useState<number>();
  const [cacheError, setCacheError] = useState("");
  const [logError, setLogError] = useState("");
  const [cacheNotice, setCacheNotice] = useState("");
  const [logNotice, setLogNotice] = useState("");
  const [cacheVersion, refreshCache] = useState(0);
  const [logVersion, refreshLogs] = useState(0);
  const { snapshot } = useWorkbench();
  const [outputOpen, setOutputOpen] = useState(false);
  const [busy, setBusy] = useState<"cache" | "logs">();

  useEffect(() => {
    if (!fullControlWorkbench) return;
    const controller = new AbortController();
    request<CacheTotals>("/settings/cache", {signal: controller.signal, headers: {"X-FF-View": pageId}})
      .then(data => { if (!controller.signal.aborted) setCache(data); }, error => {
        if (!controller.signal.aborted) { setCache(undefined); setCacheError(error.message); }
      });
    return () => controller.abort();
  }, [cacheVersion]);

  useEffect(() => {
    const controller = new AbortController();
    request<{total: number}>("/settings/logs", {signal: controller.signal})
      .then(data => { if (!controller.signal.aborted) setLogTotal(data.total); }, error => {
        if (!controller.signal.aborted) setLogError(error.message);
      });
    return () => controller.abort();
  }, [logVersion]);

  function reloadCache() {
    setCacheError("");
    setCache(undefined);
    refreshCache(current => current + 1);
  }

  async function cleanCache() {
    setBusy("cache");
    setCacheNotice("");
    try {
      const removed = await request<CacheTotals>("/settings/cache/cleanup", {method: "POST"});
      setCacheNotice(`已清理 ${cacheQuantity(removed)}${skippedNotice(removed.skipped)}。`);
      reloadCache();
    } catch (error) {
      setCacheNotice((error as Error).message);
    } finally {
      setBusy(undefined);
    }
  }

  async function cleanLogs(days: number) {
    setBusy("logs");
    try {
      if (days === 0 && !await confirmAction("清除所有群聊历史与 Agent 收发流水？正在投递的消息会保留。",
        {confirmLabel: "全部清理", danger: true})) return;
      setLogNotice("");
      const result = await request<{total: number; deleted: number}>("/settings/logs/cleanup", {method: "POST", body: {days}});
      setLogTotal(result.total);
      setLogNotice(`已清理 ${result.deleted} 条消息记录。`);
      reloadCache();
    } catch (error) {
      setLogNotice((error as Error).message);
    } finally {
      setBusy(undefined);
    }
  }

  return <>
    {fullControlWorkbench && <section className="ui-section" data-loading={!cache&&!cacheError}>
      <h3>工作台缓存清理</h3>
      <p>清理已无消息引用的临时交接文件和群聊附件。</p>
      <p>{cacheError ? "未能统计缓存" : cache ? `可清理 ${cacheQuantity(cache)}${skippedNotice(cache.skipped)}` : ""}</p>
      <div className="storage-cleanup-actions">
        {cacheError ? <button type="button" className="ui-button ui-button--secondary" onClick={reloadCache}>重试缓存统计</button> :
          <button type="button" className="ui-button ui-button--secondary"
            disabled={!!busy || !cache || cache.files + cache.directories === 0}
            onClick={() => void cleanCache()}>{busy === "cache" ? "正在清理缓存…" : "清理无引用缓存"}</button>}
      </div>
      <small role="status">{cacheNotice || cacheError}</small>
    </section>}
    {fullControlWorkbench && snapshot?.project && <section className="ui-section">
      <h3>项目输出目录清理（output）</h3>
      <p>扫描当前项目 <code>output/</code> 全部条目，自动区分建议清理的动态版本包与临时构建、需确认目录，以及固定保留的发布包与引用项。</p>
      <div className="storage-cleanup-actions">
        <button type="button" className="ui-button ui-button--secondary" onClick={() => setOutputOpen(true)}>
          分析并清理 output
        </button>
      </div>
      {outputOpen && <TopicCacheDialog project={snapshot.project} close={() => setOutputOpen(false)} />}
    </section>}
    <section className="ui-section" data-loading={logTotal===undefined&&!logError}>
      <h3>群聊与协作消息清理</h3>
      <p>仅清理群聊历史与 Agent 收发流水，保留 Agent 会话记忆、知识库和归档文档。</p>
      <small>{logError ? "未能统计消息" : logTotal === undefined ? "" : `当前共 ${logTotal} 条消息记录`}</small>
      {logError ?
        <button type="button" className="ui-button ui-button--secondary" onClick={() => {
          setLogError("");
          refreshLogs(current => current + 1);
        }}>重试消息统计</button> :
        <div className="storage-cleanup-actions" aria-busy={busy === "logs"}>
          {[30, 15, 7, 0].map(days => <button key={days} type="button"
            className={`ui-button ui-button--${days === 0 ? "danger" : "secondary"}`}
            disabled={!!busy || logTotal === undefined} onClick={() => void cleanLogs(days)}>
            {days === 0 ? "全部清理" : `清理 ${days} 天前`}</button>)}
        </div>}
      <small role="status">{logNotice || logError}</small>
    </section>
  </>;
}
