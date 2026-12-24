import {useEffect,useState} from "react";
import {discoverOperations,saveOperations,type OperationCatalog,type PluginSummary,type Operation,type PluginToolGrant} from "../../services/plugins";
import {projectKey} from "../../services/navigation";

export const bindingFor=(plugin:PluginSummary,project:string)=>plugin.bindings.find(b=>b.binding.projectPath&&
  projectKey(b.binding.projectPath)===projectKey(project))??plugin.bindings.find(b=>b.binding.scope==="global");

export function Purpose({item}:{item:Pick<PluginToolGrant,"tool"|"server"|"description">}){
  const text=item.description==null?"尚未读取用途":item.description.trim();
  const [title,...more]=(text||"插件未提供说明").split(/(?<=。)/);
  return <div className="op-purpose"><strong>{title}</strong>{more.join("").trim()&&<small>{more.join("")}</small>}
    <code>{item.tool}</code><small>{item.server}</small></div>;
}

export function PluginOperations({plugin,project,saved,back}:{plugin:PluginSummary;project:string;saved:()=>void;back:()=>void}) {
  const [alias,setAlias]=useState("");
  const binding=bindingFor(plugin,project);
  const profiles=binding?.binding.profiles??[];
  const profile=profiles.find(p=>p.alias===alias)?.alias||profiles[0]?.alias||"";
  return <div className="operation-settings">
    <div className="plugin-heading"><h3>操作授权</h3><button className="ui-button" onClick={back}>返回插件管理</button></div>
    <strong>{plugin.manifest.name}</strong><small title={project}>{project.split(/[\\/]/).filter(Boolean).at(-1)}</small>
    {!binding?.binding.enabled?<p>请在当前项目启用此插件。</p>:plugin.manifest.profiles&&!profiles.length?<p>请先添加配置并授权窗口。</p>:<>
      {profiles.length?<select aria-label="选择配置" value={profile} onChange={e=>setAlias(e.target.value)}>
        {profiles.map(p=><option key={p.alias}>{p.alias}</option>)}</select>:<small>默认配置</small>}
      <OperationEditor key={profile} project={project} profile={profile} plugin={plugin} saved={saved}/>
    </>}
  </div>;
}

function OperationEditor({project,profile,plugin,saved}:{project:string;profile:string;plugin:PluginSummary;saved:()=>void}) {
  const [catalog,setCatalog]=useState<OperationCatalog>();
  const [enabled,setEnabled]=useState(false);
  const [search,setSearch]=useState("");
  const [edits,setEdits]=useState<Record<string,boolean>>({});
  const [error,setError]=useState("");
  const [reload,setReload]=useState(0);
  const [busy,setBusy]=useState(false);
  const [review,setReview]=useState(false);
  const id=plugin.manifest.id;
  useEffect(()=>{
    const ac=new AbortController();
    discoverOperations(id,project,profile,ac.signal).then(data=>{
      if(!ac.signal.aborted) {setCatalog(data);setEnabled(data.enabled);}
    }).catch(e=>{if(!ac.signal.aborted) setError(e.message);});
    return ()=>ac.abort();
  },[id,project,profile,reload]);
  const [batch,setBatch]=useState(false);
  const [scope,setScope]=useState("");
  const [picked,pick]=useState<string[]>([]);
  if(error)return <p role="alert">{error} <button className="ui-button" onClick={()=>{
    setError("");setCatalog(undefined);setReview(false);setEdits({});pick([]);setScope("");setReload(n=>n+1);
  }}>重新加载</button></p>;
  if(!catalog)return <p role="status">正在读取操作清单…</p>;
  const key=(t:Operation)=>JSON.stringify([t.server,t.tool]);
  const visible=catalog.tools.filter(t=>[t.server,t.tool,t.description].join(" ").toLowerCase().includes(search.trim().toLowerCase()));
  const windows=catalog.windows.filter(w=>!scope||w.id===scope);
  const changes=catalog.tools.filter(t=>key(t) in edits).map(t=>({tool:t.tool,server:t.server,allow:edits[key(t)],windows:windows.map(w=>w.id)}));
  const count=(t:Operation)=>key(t) in edits?(edits[key(t)]?windows.length:0):windows.filter(w=>t.selected.includes(w.id)).length;
  function edit(items:Operation[],allow:boolean){
    setReview(false);pick([]);
    setEdits(old=>({...old,...Object.fromEntries(items.map(t=>[key(t),allow]))}));
  }
  const chosen=visible.filter(t=>picked.includes(key(t)));
  return <fieldset disabled={busy} className="operation-edit">
    <label className="op-line"><span>启用已保存的授权<small>关闭后，本项目此插件的所有配置恢复每次询问，保留选择。</small></span>
      <input type="checkbox" role="switch" checked={enabled} onChange={e=>{setEnabled(e.target.checked);setReview(false);}}/></label>
    <select aria-label="授权窗口" value={scope} disabled={!!changes.length} onChange={e=>{setScope(e.target.value);pick([]);setReview(false);}}>
      <option value="">全部可用窗口 · {catalog.windows.map(w=>w.name).join("、")}</option>
      {catalog.windows.map(w=><option key={w.id} value={w.id}>{w.name} · {w.id.slice(0,8)}</option>)}
    </select>
    <small>始终允许后参数可变，可能写入、删除或发布。请选择适用窗口，保存前复核。</small>
    {review?<><div role="status">{project} · {plugin.manifest.name} · {profile||"默认配置"} · {windows.map(w=>w.name).join("、")}
      {enabled!==catalog.enabled&&<p>所有配置将{enabled?"恢复已选授权":"暂停始终允许"}。</p>}
      {changes.map(c=><div key={JSON.stringify(c)}>{c.server} / {c.tool} · {c.allow?"始终允许":"每次询问"}</div>)}</div>
      <div className="plugin-actions"><button className="ui-button" onClick={()=>setReview(false)}>取消</button>
      <button className="ui-button ui-button--primary" onClick={async()=>{
        setBusy(true);
        try{await saveOperations(id,project,profile,catalog.version,enabled,changes);
          setReview(false);setEdits({});setCatalog(undefined);pick([]);setReload(n=>n+1);saved();
        }catch(e){setError((e as Error).message);}finally{setBusy(false);}
      }}>确认保存</button></div></>:<>
      <div className="op-line"><input type="search" placeholder="查找操作名称或用途" value={search} onChange={e=>{setSearch(e.target.value);pick([]);}}/>
        <button className="ui-button" onClick={()=>{setBatch(!batch);pick([]);}}>{batch?"退出批量":"批量授权"}</button></div>
      {batch&&<div className="plugin-actions">
        <button className="ui-button" onClick={()=>pick(visible.map(key))}>全选可见项</button>
        {[true,false].map(allow=><button key={String(allow)} className="ui-button" disabled={!chosen.length} onClick={()=>edit(chosen,allow)}>{allow?"始终允许":"每次询问"}（{chosen.length}）</button>)}
      </div>}
      {(!visible.length)&&<small>没有匹配的操作</small>}
      {[true,false].map(granted=>{
        const rows=visible.filter(t=>!!count(t)===granted);
        return rows.length>0&&<section key={String(granted)}><h4>{granted?(enabled?"已授权":"已暂停"):"每次询问"} · {rows.length}</h4>
          {rows.map(t=><div className="op-line" key={key(t)}>
            {batch&&<input type="checkbox" aria-label={t.tool} checked={picked.includes(key(t))} onChange={e=>pick(e.target.checked?[...picked,key(t)]:picked.filter(k=>k!==key(t)))}/>}
            <div><Purpose item={t}/>{granted&&<small>{count(t)<windows.length?"部分授权 · ":""}{windows.filter(w=>key(t) in edits?edits[key(t)]:t.selected.includes(w.id)).map(w=>w.name).join("、")}</small>}</div>
            {!batch&&<div className="plugin-actions">
              {count(t)<windows.length&&<button className="ui-button" onClick={()=>edit([t],true)}>{granted?"授权全部":"始终允许"}</button>}
              {granted&&<button className="ui-button" onClick={()=>edit([t],false)}>撤销</button>}
            </div>}
          </div>)}</section>;
      })}
      <button className="ui-button ui-button--primary op-save" disabled={!changes.length&&enabled===catalog.enabled} onClick={()=>setReview(true)}>保存操作授权{changes.length?" · "+changes.length:""}</button>
    </>}
  </fieldset>;
}
