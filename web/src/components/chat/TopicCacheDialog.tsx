import { useEffect, useRef, useState } from "react";
import type { Topic } from "../../store/workbenchStore";
import { cleanCache, previewCache, type CachePreview } from "../../services/topicCache";
import "../../styles/topicCache.css";

function size(bytes:number) {
  if (bytes<1024) return bytes+" B";
  const unit=Math.min(4,Math.floor(Math.log(bytes)/Math.log(1024)));
  return (bytes/1024**unit).toFixed(1)+" "+["B","KB","MB","GB","TB"][unit];
}

export function TopicCacheDialog({topic,close}:{topic:Topic;close:()=>void}) {
  const dialog=useRef<HTMLDialogElement>(null);
  const [days,setDays]=useState(30);
  const [revision,setRevision]=useState(0);
  const [preview,setPreview]=useState<CachePreview>();
  const [error,setError]=useState("");
  const [result,setResult]=useState("");
  const [confirm,setConfirm]=useState(false);
  const [armed,setArmed]=useState(false);
  useEffect(()=>{
    if (!confirm) {setArmed(false);return;}
    const timer=setTimeout(()=>setArmed(true),400);
    return ()=>clearTimeout(timer);
  },[confirm]);
  const [busy,setBusy]=useState(false);
  useEffect(()=>{dialog.current?.showModal();},[]);
  useEffect(()=>{
    const controller=new AbortController();
    const {signal}=controller;
    previewCache(topic.id,days,signal).then(data=>{
      if (!signal.aborted) setPreview(data);
    }).catch(e=>{if (!signal.aborted) setError(e.message);});
    return ()=>controller.abort();
  },[topic.id,days,revision]);

  function reload(range:number) {
    setPreview(undefined);
    setConfirm(false);
    setResult("");
    setError("");
    setDays(range);
    setRevision(v=>v+1);
  }

  async function clean() {
    if (!preview?.count || busy || !confirm || !armed) return;
    setBusy(true);
    try {
      const done=await cleanCache(topic.id,preview);
      setResult("已清理 "+done.count+" 个文件，共 "+size(done.bytes)+(done.failed?"。另有 "+done.failed+" 个文件变化或无法移除，已跳过。":"。"));
    } catch (e) {
      setError(e instanceof Error?e.message:"清理结果未确认，请重新预览");
    } finally {
      setPreview(undefined);
      setConfirm(false);
      setBusy(false);
    }
  }

  return <dialog ref={dialog} className="ui-dialog ui-dialog--medium topic-cache" aria-labelledby="cache-title"
    onClose={close} onCancel={event=>{if (busy) event.preventDefault();}}>
    <header className="dialog-header">
      <h2 id="cache-title">物理缓存清理</h2>
      <button type="button" className="icon-button" aria-label="关闭" disabled={busy} onClick={close}>×</button>
    </header>
    <div className="dialog-body">
      <div className="cache-scope">
        <strong>{topic.name}</strong>
        <select aria-label="最近修改时间" value={days} disabled={busy||confirm} onChange={e=>reload(Number(e.target.value))}>
          {[30,15,7,0].map(d=><option value={d} key={d}>{d?d+" 天前":"全部可清理项"}</option>)}
        </select>
      </div>
      <p>只清理本组已释放、无引用的项目临时文件，按文件最后修改时间筛选。保留聊天和历史。</p>
      {error?<p role="alert">{error}</p>:result?<strong role="status">{result}</strong>:!preview?
        <p role="status">正在核对缓存…</p>:<>
        <div className="cache-total" role="status"><strong>{preview.count?"可清理 "+preview.count+" 个文件":"没有可清理的文件"}</strong>
          <b>{size(preview.bytes)}</b></div>
        <code>{preview.folder}</code>
        {!!preview.count && <details><summary>查看文件明细</summary>
          {preview.files.map(file=><div className="cache-entry" key={file.name}>
            <code>{file.name}</code><span>{new Date(file.modifiedUtc).toLocaleString()} · {size(file.bytes)}</span>
          </div>)}
        </details>}
        <section><strong>已跳过</strong>
          {preview.skipped.map(item=><p key={item.reason}>{item.reason} · {item.count} 个</p>)}
          <p>旧版混用目录和未登记文件无法确认归属或用途，未纳入。其他小组、发布包、验收资料和依赖不清理。</p>
        </section>
      </>}
    </div>
    <footer className="dialog-footer">
      {confirm && preview?<div className="cache-confirm">
        <strong role="alert">永久删除「{preview.group}」{days?days+" 天前的":"全部可清理的"} {preview.count} 个缓存文件（{size(preview.bytes)}）？此操作无法撤销。</strong>
        <button type="button" className="ui-button ui-button--danger" disabled={busy||!armed} onClick={clean}>{busy?"正在清理…":"确认删除"}</button>
        <button type="button" className="ui-button" disabled={busy} onClick={()=>setConfirm(false)}>返回</button>
      </div>:<>
        <button type="button" className="ui-button" onClick={close}>关闭</button>
        {error||result?<button type="button" className="ui-button" onClick={()=>reload(days)}>重新预览</button>:
          <button type="button" className="ui-button ui-button--primary" disabled={!preview?.count} onClick={()=>setConfirm(true)}>清理缓存</button>}
      </>}
    </footer>
  </dialog>;
}
