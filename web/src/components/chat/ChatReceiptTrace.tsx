import { findMessage } from "./ChatWindow";
import { ToolProgress } from "../common/ToolProgress";
import { useCallback, useEffect, useRef, useState } from "react";
import { request } from "../../services/api";
import { pageId } from "../../services/workbenchPage";
import { LazyMarkdownBody } from "../inspector/LazyMarkdownBody";
import { formatLiveElapsed, resolveTraceSummary, type Receipt, type ReceiptTraceDetail } from "./chatModel";

const categoryNames:Record<string,string> = {
  read: "读取", write: "修改", command: "命令", collab: "协作", other: "工具"
};
const reasonLabels:Record<string,string> = {
  mixed_scope: "本轮混入私聊或跨话题内容，已自动隐藏终端详情。",
  expired: "终端内存缓存已淘汰，暂无可用快照。"
};
const activePollers = new Set<string>();
const maxActivePollers = 3;

function formatDuration(ms?:number) {
  if (ms==null || ms<0) return "";
  return ms<1000 ? `${ms}ms` : `${(ms/1000).toFixed(1).replace(/\.0$/,"")}s`;
}

function TraceCard({topic, postId, receipt, multi,pending}:{pending:string[];topic:string; postId:string; receipt:Receipt; multi:boolean}) {
  const [locate,setLocate]=useState(0);
  const [pendingIndex,setPendingIndex]=useState(0);
  const initial=receipt.trace;
  const [open,setOpen]=useState(false);
  const [loading,setLoading]=useState(false);
  const [error,setError]=useState("");
  const [detail,setDetail]=useState<ReceiptTraceDetail|null>(null);
  const [now,setNow]=useState(()=>Date.now());
  const [inView,setInView]=useState(true);
  const itemRef=useRef<HTMLDivElement>(null);
  const reqSeq=useRef(0);
  const abortRef=useRef<AbortController|null>(null);

  const route=`/topics/${encodeURIComponent(topic)}/chat/${encodeURIComponent(postId)}/receipts/${encodeURIComponent(receipt.id)}/trace`;

  const cancelInFlight=useCallback(()=>{
    abortRef.current?.abort();
    abortRef.current=null;
    reqSeq.current+=1;
  },[]);

  const load=useCallback(async(silent=false)=>{
    cancelInFlight();
    const controller=new AbortController();
    abortRef.current=controller;
    const seq=reqSeq.current;
    if (!silent) setLoading(true);
    setError("");
    try {
      const headers = pageId ? { "X-FF-View": pageId } : undefined;
      const data = await request<ReceiptTraceDetail>(route, { headers, signal: controller.signal });
      if (controller.signal.aborted || seq!==reqSeq.current) return;
      if (data.summary && !data.summary.available) {
        setDetail({
          summary: { ...data.summary, available: false, live: false, running: false, latestLine: null, latestKind: null },
          reason: data.reason,
          thought: null,
          tools: [],
          answer: null,
          truncated: false,
          toolCounts: {}
        });
      } else {
        setDetail(data);
      }
    } catch (err) {
      if (controller.signal.aborted || seq!==reqSeq.current) return;
      if (!silent) setError((err as Error).message || "无法读取终端详情");
    } finally {
      if (seq===reqSeq.current) {
        abortRef.current=null;
        if (!silent) setLoading(false);
      }
    }
  },[cancelInFlight, route]);

  useEffect(()=>()=>cancelInFlight(),[cancelInFlight]);

  const initialAvailable=initial?.available ?? false;
  const initialLive=initial?.live ?? false;
  const initialRunning=initial?.running ?? false;
  const detailAvailable=detail?.summary?.available;
  const detailLive=detail?.summary?.live;
  const detailRunning=detail?.summary?.running;

  useEffect(()=>{
    if (!initial) return;
    if (!initialAvailable) {
      if (detailAvailable!==false || detail?.thought || detail?.answer || (detail?.tools?.length ?? 0)>0) {
        cancelInFlight();
        setDetail(null);
        setLoading(false);
        if (open) void load();
      }
      return;
    }
    if ((!initialLive && detailLive===true) || (!initialRunning && detailRunning===true)) {
      cancelInFlight();
      setDetail(null);
      setLoading(false);
      if (open) void load();
    }
  },[initial, initialAvailable, initialLive, initialRunning, detailAvailable, detailLive, detailRunning, detail?.thought, detail?.answer, detail?.tools?.length, open, cancelInFlight, load]);

  const summary=initial ? resolveTraceSummary(initial, detail) : null;
  const isRunning=Boolean(summary?.available && summary?.running);

  useEffect(()=>{
    const el=itemRef.current;
    if (!el || typeof IntersectionObserver==="undefined") return;
    const observer=new IntersectionObserver(entries=>{
      setInView(entries.some(entry=>entry.isIntersecting));
    },{threshold:0.05});
    observer.observe(el);
    return ()=>observer.disconnect();
  },[]);

  useEffect(()=>{
    if (!isRunning || !inView || !summary?.startedAtUtc) return;
    let timer:number|undefined;
    const resume=()=>{
      clearInterval(timer);
      if(document.visibilityState!=="visible")return;
      setNow(Date.now());
      timer=window.setInterval(()=>setNow(Date.now()),1000);
    };
    resume();
    document.addEventListener("visibilitychange",resume);
    return ()=>{
      clearInterval(timer);
      document.removeEventListener("visibilitychange",resume);
    };
  },[isRunning, inView, summary?.startedAtUtc]);

  useEffect(()=>{
    if (!isRunning || !inView) return;
    const pollKey=`${topic}/${postId}/${receipt.id}`;
    if (!activePollers.has(pollKey) && activePollers.size>=maxActivePollers) return;
    activePollers.add(pollKey);
    let timer:number|undefined;
    const poll=()=>{
      if (document.visibilityState==="visible") void load(true);
    };
    const startTimer=()=>{
      window.clearInterval(timer);
      timer=window.setInterval(poll,2000);
    };
    const onVisibility=()=>{
      if (document.visibilityState==="visible") { poll(); startTimer(); }
      else { window.clearInterval(timer); timer=undefined; }
    };
    startTimer();
    document.addEventListener("visibilitychange",onVisibility);
    return ()=>{
      window.clearInterval(timer);
      document.removeEventListener("visibilitychange",onVisibility);
      activePollers.delete(pollKey);
    };
  },[isRunning, inView, topic, postId, receipt.id, load]);

  if (!initial || !summary) return null;

  function toggle() {
    const next=!open;
    setOpen(next);
    if (next && (!detail || summary!.live || !summary!.available)) void load();
  }

  const counts=summary.available ? Object.entries(detail?.toolCounts ?? {}).filter(([,count])=>count>0) : [];
  const tools=summary.available ? (detail?.tools ?? []) : [];
  const liveLine=summary.available ? summary.latestLine?.trim() : "";

  const elapsed=summary.startedAtUtc && (isRunning||summary.completedAtUtc)
    ?formatLiveElapsed({...summary,running:true},isRunning?now:Date.parse(summary.completedAtUtc!)):"";
  const status=!summary.available?"终端详情不可用":isRunning?"进行中":"已结束";
  const action=liveLine || (isRunning?"":summary.hasAnswer?"查看终稿":"查看处理过程");
  return <div ref={itemRef} className="chat-trace-item" data-open={open||undefined} data-available={summary.available} data-running={isRunning||undefined}>
    <div className="chat-progress-line">
      <button type="button" className="text-button chat-trace-toggle" aria-expanded={open} onClick={toggle}>
        {isRunning && <span className="chat-trace-dot" aria-hidden="true"/>}
        <span aria-hidden="true">{open?"▾":"▸"}</span>
        {multi && <strong className="chat-trace-agent">@{receipt.name}</strong>}
        {summary.available && <span className="chat-trace-live-text" title={action}>{action}</span>}
        <span>{status} {elapsed}</span>
      </button>
      {summary.available && <div className="progress-alerts">
        {!!summary.failedTools && <button type="button" className="text-button" data-failed title="查看失败步骤" onClick={()=>{
          if(!open) toggle();setLocate(n=>n+1);
        }}>失败 {summary.failedTools}</button>}
        {isRunning && !!pending.length && <button type="button" className="text-button" title="定位此窗口待确认消息" onClick={()=>{
          findMessage(document.querySelector("#group-chat .chat-thread"),pending[pendingIndex%pending.length],target=>{
            target.scrollIntoView({block:"center"});
            target.tabIndex=-1;
            target.focus({preventScroll:true});
          });
          setPendingIndex(n=>n+1);
        }}>待确认 {pending.length}</button>}
      </div>}
    </div>
    {open && <div className="ui-artifact chat-trace-panel">
      <div className="chat-trace-bar">
        {summary.available && summary.sharedTurn && <span className="chat-trace-meta">合并/追加共用本轮结果</span>}
        <div className="chat-trace-bar-actions">
          <button type="button" className="text-button" disabled={loading} onClick={()=>void load()}>{loading?"刷新中…":"刷新"}</button>
          <button type="button" className="text-button" onClick={()=>setOpen(false)}>收起</button>
        </div>
      </div>
      {error && <p className="chat-trace-note" role="alert">{error}</p>}
      {!error && loading && !detail && summary.available && <p className="chat-trace-note">正在读取终端记录…</p>}
      {!error && !summary.available && <p className="chat-trace-note">
        {reasonLabels[detail?.reason ?? ""] ?? (loading ? "正在确认终端详情状态…" : "当前暂无可展示的终端详情。")}
      </p>}
      {!error && detail && summary.available && <>
        {detail.thought && <details className="chat-trace-thought" open={false}>
          <summary>思考过程{summary.thoughtMs ? `（${formatDuration(summary.thoughtMs)}）` : ""}</summary>
          <pre>{detail.thought}</pre>
        </details>}
        {tools.length>0 ? <ToolProgress tools={tools} locate={locate}/> : counts.length>0 ? <div className="chat-trace-counts">
          {counts.map(([cat,count])=><span key={cat} className="chat-trace-pill">{categoryNames[cat] ?? cat} {count}</span>)}
        </div> : null}
        {detail.answer ? <div className="chat-trace-answer markdown-preview">
          <LazyMarkdownBody content={detail.answer} project=""/>
          {detail.truncated && <small className="chat-trace-note">终端终稿超过 64 KiB，已截断显示。</small>}
        </div> : !detail.thought && !tools.length && !counts.length ? <p className="chat-trace-note">本轮暂无可展示的思考或终端终稿。</p> : null}
      </>}
    </div>}
  </div>;
}

export function ChatReceiptTraces({topic, postId, receipts, multipleTargets,pending}:{pending:Map<string,string[]>;
  topic:string; postId:string; receipts:Receipt[]; multipleTargets:boolean;
}) {
  if (!receipts.length) return null;
  const cards=receipts.map(receipt=><TraceCard pending={pending.get(receipt.target)??[]} key={receipt.id} topic={topic} postId={postId} receipt={receipt} multi={multipleTargets}/>);
  return <div className="chat-traces" aria-label="关联终端记录">{cards}</div>;
}
