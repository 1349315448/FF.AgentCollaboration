import {useEffect,useState} from "react";
import {discoverOperations,saveOperations,type OperationCatalog,type PluginSummary,type Operation} from "../../services/plugins";
import {projectKey} from "../../services/navigation";

export function PluginOperations({plugin,project,saved}:{plugin:PluginSummary;project?:string;saved:()=>void}) {
  const [open,setOpen]=useState(false);
  const [alias,setAlias]=useState("");
  const binding=plugin.bindings.find(b=>project && b.binding.projectPath && projectKey(b.binding.projectPath)===projectKey(project))
    ?? plugin.bindings.find(b=>b.binding.scope==="global");
  const profiles=binding?.binding.profiles??[];
  const profile=alias||profiles[0]?.alias||"";
  return <div className="operation-settings">
    <button type="button" className="text-button" aria-expanded={open} onClick={()=>setOpen(!open)}>{open?"▾":"▸"} 操作授权</button>
    {open && (!project ? <p>请先选择项目。</p> : !binding?.binding.enabled ? <p>请在当前项目启用此插件。</p> :
      plugin.manifest.profiles && !profiles.length ? <p>请先添加配置并授权窗口。</p> : <>
        <div className="operation-line"><strong title={project}>{project}</strong>
          {!!profiles.length && <select aria-label="选择配置" value={profile} onChange={e=>setAlias(e.target.value)}>
            {profiles.map(p=><option key={p.alias}>{p.alias}</option>)}</select>}</div>
        <OperationEditor key={profile} project={project} profile={profile} plugin={plugin} saved={saved}/>
      </>)}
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
  if(error) return <p role="alert">{error} <button type="button" className="text-button" onClick={()=>{
    setError("");setCatalog(undefined);setReview(false);setEdits({});setReload(n=>n+1);
  }}>重新加载</button></p>;
  if(!catalog) return <p role="status">正在读取操作清单…</p>;
  const key=(t:Operation)=>JSON.stringify([t.server,t.tool]);
  const visible=catalog.tools.filter(t=>(t.server+" "+t.tool).toLowerCase().includes(search.trim().toLowerCase()));
  const changes=catalog.tools.filter(t=>key(t) in edits).map(t=>({tool:t.tool,server:t.server,allow:edits[key(t)]}));
  function edit(items:Operation[],allow:boolean){
    setReview(false);
    setEdits(old=>({...old,...Object.fromEntries(items.map(t=>[key(t),allow]))}));
  }
  const windows=catalog.windows.map(x=>x.name).join("、");
  return <fieldset disabled={busy} className="operation-edit">
    <label><input type="checkbox" checked={enabled} onChange={e=>{setEnabled(e.target.checked);setReview(false);}}/>
      启用「始终允许」 · 本项目此插件全部配置</label>
    <small>关闭后每次询问，保留原选择。开启只恢复已选项。当前配置可用窗口为 {windows}。</small>
    <div className="operation-line">
      <input type="search" placeholder="搜索操作或服务" value={search} onChange={e=>setSearch(e.target.value)}/>
      {[false,true].map(allow=><button type="button" key={String(allow)} className="text-button" disabled={!visible.length}
        onClick={()=>edit(visible,allow)}>筛选项{allow?"始终允许":"每次询问"}（{visible.length}）</button>)}
    </div>
    <div className="operation-list">
      {!visible.length && (catalog.tools.length?"没有匹配的操作":"此插件未提供可调用的操作")}
      {visible.map(t=>{
        const partial=t.selected.length>0 && t.selected.length<catalog.windows.length;
        const value=key(t) in edits ? String(edits[key(t)]) : partial?"partial":String(t.selected.length>0);
        return <div className="operation-line" key={key(t)}>
          <div><strong>{t.tool}</strong><small>{t.server} · 当前{catalog.enabled&&t.selected.length
            ?"始终允许 "+catalog.windows.filter(x=>t.selected.includes(x.id)).map(x=>x.name).join("、"):"每次询问"}</small></div>
          <select aria-label={t.tool} value={value} onChange={e=>edit([t],e.target.value==="true")}>
            {partial&&<option disabled value="partial">部分窗口</option>}
            <option value="false">每次询问</option><option value="true">始终允许</option>
          </select></div>;
      })}
    </div>
    <small>同一操作可能同时支持预览与实际执行。始终允许后参数可变，可能写入、删除数据或对外发布。插件自身的校验仍生效。</small>
    {review ? <><div role="status">{project} · {plugin.manifest.name} · {profile||"默认配置"} · {windows}
      {enabled!==catalog.enabled && <p>所有配置将{enabled?"恢复已选授权":"暂停始终允许"}。</p>}
      {changes.map(c=><div key={JSON.stringify(c)}>{c.server} / {c.tool} · {c.allow?"始终允许":"每次询问"}</div>)}</div>
      <div className="operation-line"><button type="button" className="ui-button" onClick={()=>setReview(false)}>取消</button>
      <button type="button" className="ui-button ui-button--primary" onClick={async()=>{
        setBusy(true);
        try {await saveOperations(id,project,profile,catalog.version,enabled,changes);
          setReview(false);setEdits({});setCatalog(undefined);setReload(n=>n+1);saved();
        } catch(e){setError((e as Error).message);} finally{setBusy(false);}
      }}>{busy?"正在保存…":"确认保存"}</button></div></> :
      <button type="button" className="ui-button" disabled={!changes.length&&enabled===catalog.enabled} onClick={()=>setReview(true)}>保存操作授权</button>}
  </fieldset>;
}
