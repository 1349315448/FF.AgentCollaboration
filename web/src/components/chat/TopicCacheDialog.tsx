import { useEffect, useMemo, useRef, useState } from "react";
import type { Topic } from "../../store/workbenchStore";
import {
  cleanOutputCleanup,
  previewOutputCleanup,
  type OutputCleanupCategory,
  type OutputCleanupPreview,
  type OutputCleanupResult
} from "../../services/topicCache";
import "../../styles/topicCache.css";

type Filter = "all" | OutputCleanupCategory;

function size(bytes: number) {
  if (bytes < 1024) return bytes + " B";
  const unit = Math.min(4, Math.floor(Math.log(bytes) / Math.log(1024)));
  return (bytes / 1024 ** unit).toFixed(1) + " " + ["B", "KB", "MB", "GB", "TB"][unit];
}

const categoryMeta: Record<OutputCleanupCategory, { label: string }> = {
  clean: { label: "建议清理" },
  confirm: { label: "需确认" },
  keep: { label: "固定保留" }
};

export function TopicCacheDialog({
  topic,
  project: explicitProject,
  close
}: {
  topic?: Topic;
  project?: string;
  close: () => void;
}) {
  const project = explicitProject ?? topic?.project ?? "";
  const dialog = useRef<HTMLDialogElement>(null);
  const [days, setDays] = useState(0);
  const [filter, setFilter] = useState<Filter>("all");
  const [revision, setRevision] = useState(0);
  const [preview, setPreview] = useState<OutputCleanupPreview>();
  const [selected, setSelected] = useState<Set<string>>(() => new Set());
  const [error, setError] = useState("");
  const [result, setResult] = useState<OutputCleanupResult>();
  const [confirm, setConfirm] = useState(false);
  const [acceptLoss,accept]=useState(false);
  const [armed, setArmed] = useState(false);
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    if (!confirm) { accept(false); setArmed(false); return; }
    const timer = setTimeout(() => setArmed(true), 400);
    return () => clearTimeout(timer);
  }, [confirm]);

  useEffect(() => { dialog.current?.showModal(); }, []);

  useEffect(() => {
    if (!project) { setError("请先选择一个项目"); return; }
    const controller = new AbortController();
    const { signal } = controller;
    setPreview(undefined);
    setSelected(new Set());
    setError("");
    previewOutputCleanup(project, days, signal).then(data => {
      if (signal.aborted) return;
      setPreview(data);
    }).catch(e => {
      if (!signal.aborted) setError(e instanceof Error ? e.message : "扫描 output 目录失败");
    });
    return () => controller.abort();
  }, [project, days, revision]);

  function reload(nextDays = days) {
    setConfirm(false);
    setResult(undefined);
    setError("");
    setDays(nextDays);
    setRevision(v => v + 1);
  }

  const visibleItems = useMemo(() => {
    if (!preview) return [];
    return filter === "all" ? preview.items : preview.items.filter(item => item.category === filter);
  }, [preview, filter]);

  const selectedItems = useMemo(() => {
    if (!preview) return [];
    return preview.items.filter(item => selected.has(item.path) && item.category !== "keep");
  }, [preview, selected]);

  const groups=useMemo(()=>{
    const entries=new Map<string, typeof visibleItems>();
    for(const item of visibleItems) {
      if(!entries.has(item.group)) entries.set(item.group,[]);
      entries.get(item.group)!.push(item);
    }
    return [...entries];
  },[visibleItems]);
  const impacts=selectedItems.filter(x=>x.attachmentCount>0);
  const selectedBytes = useMemo(
    () => selectedItems.reduce((sum, item) => sum + item.bytes, 0),
    [selectedItems]
  );

  function toggleItem(path: string) {
    setSelected(prev => {
      const next = new Set(prev);
      if (next.has(path)) next.delete(path);
      else next.add(path);
      return next;
    });
  }

  const recommended=visibleItems.filter(item=>item.category==="clean");
  const packages=recommended.filter(item=>item.historicalPackage);
  function choose(items:typeof recommended) {
    setSelected(new Set(items.slice(0,500).map(item=>item.path)));
  }

  function clearSelection() {
    setSelected(new Set());
  }

  async function runClean() {
    if (!preview || (impacts.length && !acceptLoss) || !selectedItems.length || busy || !confirm || !armed) return;
    setBusy(true);
    try {
      const done = await cleanOutputCleanup(
        project,
        days,
        preview.token,
        selectedItems.map(item => item.path),acceptLoss
      );
      setResult(done);
    } catch (e) {
      setError(e instanceof Error ? e.message : "清理结果未确认，请重新扫描");
    } finally {
      setPreview(undefined);
      setConfirm(false);
      setSelected(new Set());
      setBusy(false);
    }
  }

  const folderLabel = preview?.folder ?? (project ? `${project.replace(/[\\/]+$/, "")}/output` : "output");

  return (
    <dialog
      ref={dialog}
      className="ui-dialog ui-dialog--large topic-cache"
      aria-labelledby="cache-title"
      onClose={close}
      onCancel={event => { if (busy) event.preventDefault(); }}
    >
      <header className="dialog-header">
        <div>
          <h2 id="cache-title">项目输出空间清理（output）</h2>
          <strong className="cache-project">{project.split(/[\\/]/).filter(Boolean).at(-1)}</strong>
          <small className="cache-folder" title={folderLabel}>{folderLabel}</small>
        </div>
        <button type="button" className="icon-button" aria-label="关闭" disabled={busy} onClick={close}>×</button>
      </header>
      <div className="dialog-body">
        <div className="cache-scope">
          <p className="cache-intro">按产品和平台保留最近两版。时间只筛选文件，单次最多选择 500 项。</p>
          <select aria-label="最后修改时间筛选" value={days} disabled={busy || confirm} onChange={e => reload(Number(e.target.value))}>
            <option value={0}>全部时间</option>
            <option value={7}>7 天前</option>
            <option value={15}>15 天前</option>
            <option value={30}>30 天前</option>
          </select>
        </div>

        {error ? (
          <p role="alert" className="cache-error">{error}</p>
        ) : result ? (
          <div className="cache-result" role="status">
            <strong>
              已删除 {result.deleted} 项，释放 {size(result.freedBytes)}
              {result.failed ? `；另有 ${result.failed} 项删除失败或已跳过。` : "。"}
            </strong>
            {result.errors.length > 0 && (
              <ul className="cache-error-list">
                {result.errors.map(err => <li key={err}>{err}</li>)}
              </ul>
            )}
          </div>
        ) : !preview ? (
          <p role="status" className="cache-loading">正在扫描项目 output 目录…</p>
        ) : (
          <>
            <div className="cache-summary" role="status">
              <div className="cache-tabs" role="tablist" aria-label="分类筛选">
                {([
                  ["all", "全部", preview.items.length, preview.totalBytes],
                  ["clean", "建议清理", preview.cleanCount, preview.cleanBytes],
                  ["confirm", "需确认", preview.confirmCount, preview.confirmBytes],
                  ["keep", "固定保留", preview.keepCount, preview.keepBytes]
                ] as const).map(([key, label, count, bytes]) => (
                  <button
                    key={key}
                    type="button"
                    role="tab"
                    className={`cache-tab cache-tab--${key}`}
                    aria-selected={filter === key}
                    disabled={confirm}
                    onClick={() => {setFilter(key);clearSelection();}}
                  >
                    <span>{label}</span>
                    <small>{count} · {size(bytes)}</small>
                  </button>
                ))}
              </div>
              <div className="cache-quick">
                <button type="button" className="text-button" disabled={busy || confirm || !recommended.length} onClick={()=>choose(recommended)}>
                  {recommended.length>500?"选择前 500 项建议":"全选建议清理"}
                </button>
                {packages.length>0 && <button type="button" className="text-button" disabled={busy||confirm}
                  onClick={()=>choose(packages)}>只选历史包（{Math.min(500,packages.length)}）</button>}
                <button type="button" className="text-button" disabled={busy || confirm || !selectedItems.length} onClick={clearSelection}>
                  取消全选
                </button>
              </div>
            </div>

            {preview.truncated && (
              <p className="cache-note">目录文件数量较多，已按上限采样展示部分结果，请分批清理后再扫描。</p>
            )}

            {visibleItems.length === 0 ? (
              <div className="cache-empty">当前筛选下没有项目输出条目。</div>
            ) : (
              <ul className="cache-list" aria-label="项目输出条目">
                {groups.map(([group,items])=><li key={group}>
                <div className="cache-group"><strong>{group}</strong>
                  <span>可释放 {size(items.reduce((n,i)=>n+(i.category==="keep"?0:i.bytes),0))}</span></div>
                <ul aria-label={group}>
                {items.map(item => {
                  const locked = item.category === "keep";
                  const checked = !locked && selected.has(item.path);
                  return (
                    <li key={item.path} className={`cache-row cache-row--${item.category}`} data-selected={checked || undefined}>
                      <label className="cache-row-label">
                        <input
                          type="checkbox"
                          checked={checked}
                          disabled={locked || busy || confirm || (!checked && selected.size>=500)}
                          onChange={() => toggleItem(item.path)}
                          aria-label={`选择 ${item.path}`}
                        />
                        <span className="cache-row-main">
                          <span className="cache-row-top">
                            <code className="cache-row-path" title={item.path}>{item.path}</code>
                            <span className={`cache-badge cache-badge--${item.category}`}>
                              {categoryMeta[item.category].label}
                            </span>
                          </span>
                          <span className="cache-row-meta">
                            <span>{item.reason}</span>
                            <span>{item.isDirectory ? `${item.fileCount} 个文件` : "单文件"}</span>
                            <span>{new Date(item.modifiedUtc).toLocaleDateString()}</span>
                          </span>
                        </span>
                        <b className="cache-row-size">{size(item.bytes)}</b>
                      </label>
                    </li>
                  );
                })}</ul></li>)}
              </ul>
            )}
          </>
        )}
      </div>

      <footer className="dialog-footer cache-footer">
        {confirm && preview ? (
          <div className="cache-confirm">
            <strong role="alert">
              永久删除以下 {selectedItems.length} 项（共 {size(selectedBytes)}）？此操作无法撤销。
            </strong>
            <div className="cache-confirm-paths">
              {selectedItems.map(item => <code key={item.path}>{item.path} ({size(item.bytes)}){item.attachmentCount>0?" · 历史附件":""}</code>)}
            </div>
            {impacts.length>0 && <label className="cache-impact">
              <input type="checkbox" disabled={busy} checked={acceptLoss} onChange={e=>accept(e.target.checked)}/>
              我确认删除 {impacts.length} 个历史附件原件，保留消息，附件将无法再打开
            </label>}
            <div className="cache-confirm-actions">
              <button type="button" className="ui-button" disabled={busy} onClick={() => setConfirm(false)}>返回</button>
              <button type="button" className="ui-button ui-button--danger" disabled={busy || !armed || (impacts.length>0 && !acceptLoss)} onClick={runClean}>
                {busy ? "正在清理…" : "确认删除"}
              </button>
            </div>
          </div>
        ) : (
          <>
            <span className="cache-selection-stat">
              {preview && !result && !error ? `已选 ${selectedItems.length} 项 · ${size(selectedBytes)}` : ""}
            </span>
            <div className="cache-footer-actions">
              <button type="button" className="ui-button" onClick={close}>关闭</button>
              {error || result ? (
                <button type="button" className="ui-button ui-button--primary" onClick={() => reload(days)}>重新扫描</button>
              ) : (
                <button
                  type="button"
                  className="ui-button ui-button--danger"
                  disabled={!preview || !selectedItems.length}
                  onClick={() => setConfirm(true)}
                >
                  删除所选
                </button>
              )}
            </div>
          </>
        )}
      </footer>
    </dialog>
  );
}
