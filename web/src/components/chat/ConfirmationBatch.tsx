import { useLayoutEffect, useMemo, useState } from "react";
import type { ChatPost, UserConfirmation } from "./chatModel";
import { UserConfirmationCard } from "./UserConfirmationCard";

function needsReview(c:UserConfirmation) {
  const {kind,riskNote}=c.request;
  return !!riskNote?.trim() || ["plugin_uninstall","local_command","release_sign"].includes(kind) ||
    (kind==="plugin_call" && c.request.operation?.review===true);
}

export function confirmationGroups(posts:ChatPost[]) {
  const buckets=new Map<string,UserConfirmation[]>();
  for(const {confirmation:c} of posts) {
    if(!c?.canDecide || c.status!=="pending" || c.request.choices?.length || c.request.kind==="secret_create" ||
       !c.topic || !c.requester || !c.project) continue;
    const {kind,operation,pluginId,canRemember}=c.request;
    // 缺少宿主分组信息的旧卡和单独确认的工具都不可合批。
    if(kind==="plugin_call" && (!pluginId || !operation?.batchKey || !operation.tool ||
        typeof operation.review!=="boolean")) continue;
    const key=JSON.stringify([c.topic,c.project,c.requester,kind,needsReview(c),canRemember===true,
      kind==="plugin_call"?pluginId:null,operation?.batchKey]);
    const group=buckets.get(key)??[];
    group.push(c);
    buckets.set(key,group);
  }
  const map=new Map<string,UserConfirmation[]>();
  for(const group of buckets.values()) if(group.length>1) for(const item of group) map.set(item.id,group);
  return map;
}

type Selection=Map<string,boolean|"new">;

// The first post is only a visual anchor. Its completion must not reset the remaining choices.
export function reconcileSelection(previous:Selection,posts:ChatPost[],groups:Map<string,UserConfirmation[]>) {
  const next=new Map(previous);
  for(const {confirmation:c} of posts) if(c && c.status!=="pending") next.delete(c.id);
  for(const group of new Set(groups.values())) {
    const initial=!group.some(c=>previous.has(c.id));
    for(const c of group) if(!next.has(c.id)) next.set(c.id,initial?!needsReview(c):"new");
  }
  return next.size===previous.size && [...next].every(([id,on])=>previous.get(id)===on)?previous:next;
}

export function useBatchSelection(topic:string,posts:ChatPost[],groups:Map<string,UserConfirmation[]>) {
  const key="ff.confirmation.selection."+topic;
  const [saved,setSaved]=useState<Selection>(()=>{
    try {return new Map(JSON.parse(sessionStorage.getItem(key)??"[]"));}
    catch {return new Map();}
  });
  const selection=useMemo(()=>reconcileSelection(saved,posts,groups),[saved,posts,groups]);
  useLayoutEffect(()=>{
    if(selection!==saved) setSaved(selection);
  },[selection,saved]);
  useLayoutEffect(()=>{
    try {
      if(selection.size) sessionStorage.setItem(key,JSON.stringify([...selection]));
      else sessionStorage.removeItem(key);
    } catch { /* In private browsing the in-memory selection still survives anchor changes. */ }
  },[key,selection]);
  function select(cards:UserConfirmation[],checked:boolean) {
    setSaved(prev=>{
      const next=new Map(prev);
      for(const c of cards) next.set(c.id,checked);
      return next;
    });
  }
  return {selection,select};
}

const labels:Record<UserConfirmation["request"]["kind"],string>={
  approval:"授权",schedule_create:"定时任务",local_command:"本机命令",secret_create:"创建密钥",
  plugin_call:"插件调用",release_sign:"发布签署",plugin_install:"安装插件",plugin_grant:"授权插件",plugin_uninstall:"卸载插件"
};

function summary(c:UserConfirmation) {
  const a=c.request;
  return a.kind==="plugin_call"?[a.operation?.tool,a.fields?.find(f=>f.role==="arguments")?.value].join(" · ")
    :[a.title,a.command||a.summary].join(" · ");
}

export function ConfirmationBatch({topic,cards,anchors,notice,busy,decide,selection,select,issue,review,close,previewing}:{
  selection:Selection;select:(cards:UserConfirmation[],checked:boolean)=>void;
  anchors:Map<string,string>;
  topic:string;cards:UserConfirmation[];notice:(message:string)=>void;busy:boolean;
  decide:(items:UserConfirmation[],decision:"confirm"|"reject",remember?:boolean)=>void;
  issue?:{id:string;message:string;remaining:string[]};
  previewing?:boolean;
  review?:(cards:UserConfirmation[])=>void;close?:()=>void;
}) {
  const [expanded,expand]=useState<string>();
  const items=cards.filter(c=>selection.get(c.id)===true);
  const incoming=cards.filter(c=>selection.get(c.id)==="new").length;
  const remember=cards.every(c=>c.request.kind==="plugin_call" && c.request.canRemember===true);
  const first=cards[0];
  const disabled=busy||!items.length;
  return <section hidden={previewing} className={"chat-confirmation confirmation-batch"+(close?" confirmation-review":"")}
    aria-label={close?"抽屉复核":"批量确认"} aria-busy={busy}>
    <header>
      <div className="chat-confirmation-heading">
        <strong>{first.name} · {labels[first.request.kind]} · 已选 {items.length}/{cards.length} 项</strong>
        {close ? <button type="button" className="text-button" onClick={close}>关闭复核</button> :
          <button type="button" className="text-button" onClick={()=>review?.(cards)}>抽屉复核</button>}
      </div>
      <div className="confirmation-tools">
        <button type="button" className="text-button" disabled={busy} onClick={()=>select(cards,true)}>全选当前项</button>
        <button type="button" className="text-button" disabled={busy} onClick={()=>select(cards,false)}>清空选择</button>
        {needsReview(first)&&<span className="chat-confirmation-risk">请逐项核对风险</span>}
        {incoming>0&&<span role="status">另有 {incoming} 项新到达未勾选</span>}
      </div>
    </header>
    <div className="confirmation-list">
      {cards.map((c,index)=>{
        const open=!!close||expanded===c.id;
        const label=summary(c);
        return <div className="confirmation-row" key={c.id} data-card={!close?c.id:undefined} data-message={!close&&index?anchors.get(c.id):undefined}>
          <div className="confirmation-line">
            <input type="checkbox" aria-label={"选择第 "+(index+1)+" 项"} checked={selection.get(c.id)===true} disabled={busy}
              onChange={e=>select([c],e.target.checked)}/>
            {close?<strong>{label}</strong>:
              <button type="button" aria-expanded={open} onClick={()=>expand(open?undefined:c.id)}>{label}</button>}
            {selection.get(c.id)==="new"&&<span>新到达</span>}
          </div>
          {issue?.id===c.id&&<p role="alert">{issue.message}</p>}
          {open&&<UserConfirmationCard topic={topic} confirmation={c} notice={notice} locked={busy} reviewOnly={!!close}/>}
        </div>;
      })}
    </div>
    <footer>
      {close&&issue&&cards.some(c=>issue.remaining.includes(c.id))&&<p className="confirmation-error" role="alert">{issue.message}</p>}
      {remember&&<p className="chat-confirmation-hint">始终允许仅限本项目、本窗口和当前配置的所选操作。后续参数可变，含实际写入或删除。逐项成功后生效，可在插件管理中撤销。</p>}
      <div className="chat-confirmation-actions">
        <button type="button" className="ui-button ui-button--ghost ui-button--compact" disabled={disabled}
          onClick={()=>decide(items,"reject")}>批量拒绝</button>
        <button type="button" className="ui-button ui-button--primary ui-button--compact" disabled={disabled}
          onClick={()=>decide(items,"confirm")}>{remember?"仅允许本次选中":"确认选中"} {items.length} 项</button>
        {remember&&<button type="button" className="ui-button ui-button--compact" disabled={disabled}
          onClick={()=>decide(items,"confirm",true)}>始终允许所选操作</button>}
      </div>
    </footer>
  </section>;
}
