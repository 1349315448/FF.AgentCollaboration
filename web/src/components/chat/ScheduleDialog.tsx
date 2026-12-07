import { useEffect, useId, useRef, useState } from "react";
import { confirmAction } from "../../services/feedback";
import { deleteSchedule, readSchedules, scheduleOutcomes, schedulePresets, scheduleTime, toggleSchedule, triggerSchedule,
  type Schedule } from "../../services/schedules";

export function ScheduleDialog({topic,archived,close,preset}:{
  topic:string;archived:boolean;close:()=>void;preset:(example:string)=>void;
}) {
  const dialog=useRef<HTMLDialogElement>(null);
  const title=useId();
  const [catalog,setCatalog]=useState<Awaited<ReturnType<typeof readSchedules>>>();
  const [busy,setBusy]=useState<string>();
  const [error,setError]=useState("");
  const [notice,setNotice]=useState("");
  const [reload,setReload]=useState(0);
  useEffect(()=>{dialog.current?.showModal();},[]);
  useEffect(()=>{
    if (busy) return;
    const controller=new AbortController();
    let reading=false;
    async function load() {
      if (reading) return;
      reading=true;
      try {
        const result=await readSchedules(topic,controller.signal);
        if (!controller.signal.aborted) setCatalog(result);
      } catch (error) {
        if (!controller.signal.aborted) setError((error as Error).message);
      } finally {reading=false;}
    }
    void load();
    const timer=window.setInterval(()=>void load(),5000);
    return ()=>{controller.abort();window.clearInterval(timer);};
  },[topic,busy,reload]);

  async function act(item:Schedule,action:"toggle"|"trigger"|"delete") {
    if (busy) return;
    setBusy(item.id);setNotice("");setError("");
    try {
      if (action==="delete") {
        if (!await confirmAction(`删除「${item.name}」？已发到群聊的消息会保留。`,{confirmLabel:"删除",danger:true})) return;
        await deleteSchedule(topic,item.id);
      } else if (action==="trigger") {
        const {outcome}=await triggerSchedule(topic,item.id);
        setNotice(scheduleOutcomes[outcome]??"已处理触发请求");
      } else {
        await toggleSchedule(topic,item.id,item.status!=="enabled");
      }
      setCatalog(await readSchedules(topic,new AbortController().signal));
    } catch (error) {setError((error as Error).message);}
    finally {setBusy(undefined);}
  }

  return <dialog ref={dialog} className="ui-dialog ui-dialog--medium schedule-dialog" aria-labelledby={title}
    onClose={close} onCancel={event=>{if(busy)event.preventDefault();}}>
    <header className="dialog-header">
      <h2 id={title}>定时任务</h2>
      <button type="button" className="icon-button" aria-label="关闭定时任务" disabled={!!busy} onClick={()=>dialog.current?.close()}>×</button>
    </header>
    <div className="dialog-body schedule-body">
      {!catalog && !error && <p role="status">正在加载定时任务…</p>}
      {error && <p role="alert" className="form-error">{error} <button type="button" className="text-button"
        onClick={()=>{setError("");setReload(value=>value+1);}}>重试</button></p>}
      {notice && <p role="status">{notice}</p>}
      {catalog && !catalog.tasks.length && <div className="schedule-empty">
        <strong>当前小组暂无定时任务</strong>
        <p>可点下方模板快速填入群聊，发给指定 Agent 生成确认卡。</p>
      </div>}
      {catalog?.tasks.map(item=><article className="schedule-item" key={item.id} aria-label={item.name}>
        <div className="schedule-item-main">
          <div className="schedule-item-title"><strong>{item.name}</strong><small>{item.targetName??"已移除的 Agent"}</small></div>
          {item.status!=="completed" ? <label className="schedule-toggle">
            <input type="checkbox" role="switch" aria-label={`启用 ${item.name}`} checked={item.status==="enabled"}
              disabled={archived || !!busy || !item.targetName} onChange={()=>void act(item,"toggle")}/>
            {item.status==="enabled" ? "启用中" : "已暂停"}
          </label> : <small>已结束</small>}
        </div>
        <p>{item.rule.kind==="once"?"单次":item.rule.kind==="cron"?`Cron ${item.rule.cron}`:`每 ${item.rule.intervalSeconds} 秒`}
          {item.rule.activeWindow && ` · ${item.rule.activeWindow.start}–${item.rule.activeWindow.end}`}
          {` · 已派单 ${item.runCount}${item.rule.maxRuns!=null?`/${item.rule.maxRuns}`:""} 次`}</p>
        {item.status==="enabled" && item.nextRunUtc!=null && <p>下次 {scheduleTime(item.nextRunUtc,catalog.timeZone)}</p>}
        {item.lastOutcome && <p>上次 · {scheduleOutcomes[item.lastOutcome]}</p>}
        <details><summary>派单正文</summary><pre>{item.message}</pre></details>
        <div className="schedule-actions">
          {item.status!=="completed" && <button type="button" className="ui-button ui-button--compact ui-button--secondary"
            disabled={archived || !!busy || !item.targetName} onClick={()=>void act(item,"trigger")}>立即触发一次</button>}
          <button type="button" className="ui-button ui-button--compact ui-button--ghost danger"
            disabled={!!busy} onClick={()=>void act(item,"delete")}>删除</button>
        </div>
      </article>)}
      {catalog?.tasks.length ? <small>按工作台时区 {catalog.timeZone} 执行</small> : null}
      {!archived && <section className="schedule-presets" aria-label="快速新增定时任务">
        <div className="schedule-presets-head">
          <strong>快速新增定时任务</strong>
          <small>点击模板填入群聊输入框，补全任务内容并 @目标 Agent 即可发起确认</small>
        </div>
        <div className="schedule-presets-list">
          {schedulePresets.map(({label,example})=><button key={label} type="button" className="ui-button ui-button--compact ui-button--secondary"
            disabled={!!busy} onClick={()=>{
              preset(example);
              dialog.current?.close();
              window.requestAnimationFrame(()=>document.getElementById("group-chat-input")?.focus());
            }}>{label}</button>)}
        </div>
      </section>}
    </div>
  </dialog>;
}
