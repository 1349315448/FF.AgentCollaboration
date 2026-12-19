import { memo, useEffect, useLayoutEffect, useRef, useState } from "react";
import { LazyMarkdownBody } from "../inspector/LazyMarkdownBody";

interface TurnInput {text:string; sender?:string; shortId?:string; attachments:number; hasDocument:boolean}
interface ToolStep {
  id:string; name:string; category:"read"|"write"|"command"|"collab"|"other"; target:string;
  input:string; output:string; status:"running"|"completed"|"failed"; elapsedMs?:number;
}
interface Entry {
  id:number; kind:"turn"|"divider"|"notice"|"error"; text?:string; input?:TurnInput; steeredInputs?:TurnInput[];
  thought?:string; thoughtTail?:string; thoughtMs:number; tools?:ToolStep[]; approvals?:string[]; answer?:string; inProgress:boolean; error?:string;
  thoughtAfterAnswer?:boolean;
  notices?: {text:string; willRetry:boolean}[];
  noticesBeforeOutput?:number;
  startedAtUtc?:string; completedAtUtc?:string;
}
interface TranscriptBatch {revision:number; firstId:number; reset:boolean; entries:Entry[]}

function seconds(ms:number) {
  return ms<1000 ? `${ms} ms` : `${(ms/1000).toFixed(1).replace(/\.0$/,"")} 秒`;
}
const actionNames={read:"读取",write:"修改",command:"命令",collab:"协作",other:"工具"};
const toolStates={running:"进行中",completed:"完成",failed:"失败"};

function latestLine(text?:string) {
  if (!text) return "";
  const lines=text.replace(/\u001b\[[0-9;]*[A-Za-z]/g,"").split(/\r?\n/).map(line=>line.trim()).filter(Boolean);
  return (lines.at(-1)??"").replace(/\s+/g," ").slice(0,220);
}
function formatToolPreview(tool:ToolStep) {
  const label=`${actionNames[tool.category]} ${tool.target||tool.name}`.trim();
  const out=tool.category!=="read" || tool.status==="failed" ? latestLine(tool.output) : "";
  return out ? `${label} · ${out}` : label;
}

function formatClock(iso?:string) {
  if (!iso) return "";
  const date=new Date(iso);
  if (Number.isNaN(date.getTime())) return "";
  return date.toLocaleTimeString([],{hour12:false,hour:"2-digit",minute:"2-digit",second:"2-digit"});
}
function formatElapsed(ms:number) {
  const total=Math.max(0,Math.floor(ms/1000));
  const hours=Math.floor(total/3600), mins=Math.floor((total%3600)/60), secs=total%60;
  const pad=(n:number)=>String(n).padStart(2,"0");
  return hours>0 ? `${pad(hours)}:${pad(mins)}:${pad(secs)}` : `${pad(mins)}:${pad(secs)}`;
}
function TurnTiming({startedAtUtc,completedAtUtc,inProgress}:{startedAtUtc?:string;completedAtUtc?:string;inProgress:boolean}) {
  const startMs=startedAtUtc ? Date.parse(startedAtUtc) : Number.NaN;
  const [now,setNow]=useState(()=>Date.now());
  useEffect(()=>{
    if (!inProgress || Number.isNaN(startMs)) return;
    setNow(Date.now());
    const timer=window.setInterval(()=>setNow(Date.now()),1000);
    return ()=>window.clearInterval(timer);
  },[inProgress,startMs]);
  if (Number.isNaN(startMs)) return null;
  const startLabel=formatClock(startedAtUtc);
  if (inProgress) {
    return <time className="platform-turn-time" dateTime={startedAtUtc} data-live="true">
      开始 {startLabel} · 已工作 {formatElapsed(now-startMs)}
    </time>;
  }
  const endLabel=formatClock(completedAtUtc);
  return <time className="platform-turn-time" dateTime={startedAtUtc}>
    {endLabel ? `${startLabel} – ${endLabel}` : startLabel}
  </time>;
}

function Input({input,added=false,timing}:{input:TurnInput;added?:boolean;timing?:{startedAtUtc?:string;completedAtUtc?:string;inProgress:boolean}}) {
  const fromUser=!input.sender || input.sender==="工作台用户";
  return <div className="platform-turn-input" data-added={added||undefined} data-own={fromUser||undefined}>
    <small className="platform-turn-head">
      <span>{added && "追加 · "}{fromUser?"你":"@"+input.sender}{input.shortId && " · "+input.shortId}
        {input.attachments>0 && ` · 附件 ${input.attachments}`}{input.hasDocument && " · 交接文档"}
      </span>
      {timing && <TurnTiming {...timing}/>}
    </small>
    {input.text && <div>{input.text}</div>}
  </div>;
}

function ToolRow({tool,details}:{tool:ToolStep;details:boolean}) {
  return <li className="platform-step" data-status={tool.status}>
    <div className="platform-step-line">
      <span className="platform-step-kind">{actionNames[tool.category]}</span>
      <span className="platform-step-target" title={tool.target||tool.name}>{tool.target||tool.name}</span>
      <span className="platform-step-status">{tool.status==="failed"?"✗ ":tool.status==="completed"?"✓ ":""}{toolStates[tool.status]}
        {tool.elapsedMs!=null && " · "+seconds(tool.elapsedMs)}
      </span>
    </div>
    {details && <div className="platform-step-detail">
      {tool.target && <small>{tool.name}</small>}
      {tool.input && <><small>参数</small><pre>{tool.input}</pre></>}
      {tool.output && <><small>输出</small><pre>{tool.output}</pre></>}
    </div>}
  </li>;
}

function Steps({entry,live}:{entry:Entry;live:boolean}) {
  const [choice,setChoice]=useState<boolean>();
  const bodyRef=useRef<HTMLDivElement>(null);
  const followBody=useRef(true);
  const lastBodyScroll=useRef(0);
  const latestSource=useRef<{thought:string;toolKey:string;prefer:"thought"|"tool"}>({thought:"",toolKey:"",prefer:"thought"});
  const tools=entry.tools??[], approvals=entry.approvals??[];
  const reads=tools.filter(tool=>tool.category==="read").length, failures=tools.filter(tool=>tool.status==="failed").length;
  const writes=tools.filter(tool=>tool.category==="write").length, commands=tools.filter(tool=>tool.category==="command").length;
  const wasLive=useRef(live);
  useEffect(()=>{
    if (wasLive.current && !live) setChoice(undefined);
    if (!wasLive.current && live) followBody.current=true;
    wasLive.current=live;
  },[live]);
  const open=choice??live, details=!live;
  const latest=(entry.thoughtTail??entry.thought)?.trim().split(/[。！？\n]+/).filter(Boolean).at(-1)?.slice(-200);
  const lastTool=tools.at(-1);
  const thoughtKey=(entry.thoughtTail??entry.thought??"").slice(-240);
  const toolKey=lastTool ? `${lastTool.id}:${lastTool.status}:${lastTool.output.length}` : "";
  if (thoughtKey!==latestSource.current.thought) latestSource.current={thought:thoughtKey,toolKey,prefer:"thought"};
  else if (toolKey!==latestSource.current.toolKey) latestSource.current={thought:thoughtKey,toolKey,prefer:"tool"};
  useLayoutEffect(()=>{
    const box=bodyRef.current;
    if (!open || !live || !box || !followBody.current) return;
    box.scrollTop=box.scrollHeight;
    lastBodyScroll.current=box.scrollTop;
  },[open,live,tools.length,toolKey,thoughtKey]);
  if (!entry.thought && !tools.length && !approvals.length && !live) return null;
  const summary=[entry.thought && (entry.thoughtMs?`思考 ${seconds(entry.thoughtMs)}`:"思考"),
    reads>0 && `探索 ${reads} 次`,writes>0 && `修改 ${writes} 处`,commands>0 && `命令 ${commands} 次`,
    tools.length>0 && !reads && !writes && !commands && `工具 ${tools.length} 次`,
    approvals.length>0 && `审批 ${approvals.length} 次`].filter(Boolean);
  const running=[...tools].reverse().find(tool=>tool.status==="running");
  const thoughtPreview=latest?.replace(/\s+/g," ").trim()??"";
  const toolPreview=lastTool ? formatToolPreview(lastTool) : "";
  const preview=!live ? ""
    : running ? formatToolPreview(running)
    : latestSource.current.prefer==="tool" ? (toolPreview || thoughtPreview || "等待模型响应…")
    : (thoughtPreview || toolPreview || "等待模型响应…");
  const showPreview=live && Boolean(preview) && (!open || Boolean(running) || latestSource.current.prefer==="tool");
  return <section className="platform-steps" data-live={live||undefined}>
    <button type="button" className="platform-steps-toggle" aria-expanded={open} onClick={()=>{
      const next=!open;
      if (next && live) followBody.current=true;
      setChoice(next);
    }}>
      <span aria-hidden="true">{open?"▾":"▸"}</span>
      {live && <span className="platform-status-spin" aria-hidden="true"/>}
      <span className="platform-steps-label">{live?"执行进度":summary.join(" · ")||"执行步骤"}</span>
      {showPreview && <span className="platform-steps-preview" title={preview}>{preview}</span>}
      {failures>0 && <strong className="platform-step-failure">✗ {failures} 项失败</strong>}
    </button>
    {open && <div className="platform-steps-body" ref={bodyRef} onScroll={()=>{
      const box=bodyRef.current;
      if (!box || !box.clientHeight) return;
      const gap=box.scrollHeight-box.clientHeight-box.scrollTop;
      if (gap<=24) followBody.current=true;
      else if (box.scrollTop<lastBodyScroll.current-1) followBody.current=false;
      lastBodyScroll.current=box.scrollTop;
    }}>
      {latest && <div className="platform-thought" data-summary={!details||undefined}>{details ? entry.thought : latest}</div>}
      {live && !latest && !tools.length && <small>等待模型响应…</small>}
      {!!tools.length && <ul>{tools.map(tool=><ToolRow key={tool.id} tool={tool} details={details}/>)}</ul>}
      {!!approvals.length && <ul className="platform-step-approvals">{approvals.map((value,index)=><li key={index}>{value}</li>)}</ul>}
    </div>}
  </section>;
}

const ConversationEntry=memo(function ConversationEntry({entry,project}:{entry:Entry;project:string}) {
  if (entry.kind==="error") return <EngineError title="引擎错误" text={entry.text}/>;
  if (entry.kind!=="turn") return <div className={`platform-transcript-${entry.kind}`}>{entry.text}</div>;
  const notices=entry.notices??[];
  const history=entry.noticesBeforeOutput??0;
  const messages=notices.map((notice,index)=>notice.text===entry.error ? null : <EngineError key={index}
    historical={index<history}
    title={notice.willRetry ? (index>=history && entry.inProgress && index===notices.length-1 ? "引擎正在重试" : "引擎重试提示") : "引擎错误"}
    text={notice.text}/>);
  const liveSteps=entry.inProgress && Boolean(!entry.answer || entry.thoughtAfterAnswer || entry.tools?.some(tool=>tool.status==="running"));
  const timing=entry.startedAtUtc ? {startedAtUtc:entry.startedAtUtc,completedAtUtc:entry.completedAtUtc,inProgress:entry.inProgress} : undefined;
  return <article className="platform-turn">
    {entry.input ? <Input input={entry.input} timing={timing}/> : timing && <div className="platform-turn-time-row"><TurnTiming {...timing}/></div>}
    {entry.steeredInputs?.map((input,index)=><Input key={input.shortId??index} input={input} added/>)}
    {messages.slice(0,history)}
    <Steps entry={entry} live={liveSteps}/>
    {entry.answer && <div className="platform-answer markdown-preview"><LazyMarkdownBody content={entry.answer} project={project}/></div>}
    {entry.inProgress && !liveSteps && <div className="platform-answer-progress" role="status">
      <span className="platform-status-spin" aria-hidden="true"/>继续处理中…
    </div>}
    {messages.slice(history)}
    {entry.error && <EngineError title="本轮未完成" text={entry.error}/>}
  </article>;
});

function EngineError({title,text,historical}:{title:string;text?:string;historical?:boolean}) {
  return <div className="platform-turn-error" data-history={historical||undefined} role={historical?undefined:"status"}><strong>{title}</strong><div>{text}</div></div>;
}

export function PlatformRichView({id,project,active,booting=false,revealId}:{id:string;project:string;active:boolean;booting?:boolean;revealId?:number}) {
  const region=useRef<HTMLDivElement>(null);
  const scroller=useRef<HTMLDivElement>(null);
  const contents=useRef<HTMLDivElement>(null);
  const [visible,setVisible]=useState(false);
  const [connected,setConnected]=useState(false);
  const [entries,setEntries]=useState<Entry[]>([]);
  const revision=useRef(-1);
  const following=useRef(true);
  const lastScrollTop=useRef(0);
  const [away,setAway]=useState(false);

  useEffect(()=>{
    const node=region.current;
    if (!node) return;
    let intersects=false;
    const update=()=>setVisible(intersects && document.visibilityState==="visible");
    const observer=new IntersectionObserver(([entry])=>{intersects=entry.isIntersecting;update();});
    observer.observe(node);
    document.addEventListener("visibilitychange",update);
    return ()=>{observer.disconnect();document.removeEventListener("visibilitychange",update);};
  },[]);
  useEffect(()=>{
    if (!active || !visible) return;
    const source=new EventSource(`/api/windows/${id}/platform-transcript/stream`);
    source.onmessage=event=>{
      const batch:TranscriptBatch=JSON.parse(event.data);
      if (batch.revision<revision.current || batch.revision===revision.current && !batch.reset) return;
      revision.current=batch.revision;
      setConnected(true);
      setEntries(previous=>{
        const next=new Map(batch.reset ? [] : previous.filter(entry=>entry.id>=batch.firstId).map(entry=>[entry.id,entry]));
        for (const entry of batch.entries) next.set(entry.id,entry);
        return [...next.values()].sort((a,b)=>a.id-b.id);
      });
    };
    source.onerror=()=>setConnected(false);
    return ()=>source.close();
  },[id,visible,active]);

  const followEnd=()=>{
    const node=scroller.current;
    if (!node || !node.clientHeight || !following.current) return;
    node.scrollTop=node.scrollHeight;
    lastScrollTop.current=node.scrollTop;
  };
  // Re-entering a pane starts at the latest turn. Stream updates and tab visibility
  // changes alone must never pull a reader away from history.
  useLayoutEffect(()=>{
    if (!active) return;
    following.current=true;
    lastScrollTop.current=0;
    setAway(false);
    followEnd();
  },[active,revealId]);
  useLayoutEffect(followEnd,[entries,visible]);
  useEffect(()=>{
    if (!contents.current || !scroller.current) return;
    const observer=new ResizeObserver(followEnd);
    observer.observe(contents.current);
    observer.observe(scroller.current);
    return ()=>observer.disconnect();
  },[]);

  return <section className="platform-rich-view" hidden={!active} ref={region} aria-label="平台终端对话">
    <div className="platform-transcript" ref={scroller} tabIndex={0} onScroll={()=>{
      const node=scroller.current;
      if (!node || !node.clientHeight) return;
      const gap=node.scrollHeight-node.clientHeight-node.scrollTop;
      if (gap<=30) {
        following.current=true;
        setAway(false);
      } else if (node.scrollTop<lastScrollTop.current-1) {
        following.current=false;
        setAway(true);
      } else if (following.current) {
        node.scrollTop=node.scrollHeight;
      }
      lastScrollTop.current=node.scrollTop;
    }}>
      <div className="platform-transcript-content" ref={contents}>
        {!entries.length && !booting && <p className="platform-transcript-empty">{connected?"输入消息开始对话":"正在连接对话…"}</p>}
        {!!entries.length && !connected && <p className="platform-transcript-notice" role="status">正在重新连接对话…</p>}
        {entries.map(entry=><ConversationEntry key={entry.id} entry={entry} project={project}/>)}
      </div>
    </div>
    {away && <button type="button" className="button compact platform-bottom" onClick={()=>{
      following.current=true; setAway(false); followEnd();
    }}>↓ 回到底部</button>}
  </section>;
}
