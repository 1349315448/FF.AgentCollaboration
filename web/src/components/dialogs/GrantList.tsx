import {useState} from "react";
import {confirmAction} from "../../services/feedback";
import {editGrants,type PluginSummary,type PluginToolGrant as Grant} from "../../services/plugins";
import {Purpose} from "./PluginOperations";

export function GrantList({project,plugins,rows,refresh}:{project:string;plugins:PluginSummary[];rows:Grant[];refresh:()=>void}){
  const [search,filter]=useState(""),[batch,toggle]=useState(false),[picked,pick]=useState<string[]>([]);
  const [error,report]=useState(""),[busy,lock]=useState(false);
  const name=(id:string)=>id==="@platform"?"工作台操作":plugins.find(p=>p.manifest.id===id)?.manifest.name??id;
  const visible=rows.filter(g=>[name(g.pluginId),g.pluginId,g.profile||"默认配置",g.server,g.description,g.windowName,g.tool].join(" ").toLowerCase().includes(search.trim().toLowerCase()));
  const selected=visible.filter(g=>picked.includes(g.id));
  async function save(list:Grant[],plugin?:string){
    if(!list.length||busy)return;
    const enabled=plugin?!list[0].enabled:undefined;
    lock(true);report("");
    try{
      if(!await confirmAction((plugin?(enabled?"恢复":"暂停")+name(plugin)+" 全部配置的已保存授权":"撤销所选授权")+" · "+list.length+" 项\n"+project+"\n"+list.map(g=>[g.windowName,g.profile||"默认配置",g.tool].join(" / ")).join("\n")))return;
      await editGrants(project,list.map(g=>g.id),plugin,enabled);pick([]);refresh();
    }catch(e){report((e as Error).message);}finally{lock(false);}
  }
  return <fieldset className="grant-list" disabled={busy}>
    <div className="op-line"><input type="search" placeholder="搜索插件、操作、配置或成员" value={search} onChange={e=>{filter(e.target.value);pick([]);}}/>
      <button className="ui-button" onClick={()=>{toggle(!batch);pick([]);}}>{batch?"退出批量":"批量管理"}</button></div>
    {batch&&<div className="plugin-actions"><button className="ui-button" onClick={()=>pick(visible.map(g=>g.id))}>全选可见项</button>
      <button className="ui-button" disabled={!selected.length} onClick={()=>void save(selected)}>撤销选中 · {selected.length}</button></div>}
    {error&&<p role="alert">{error}</p>}
    {!visible.length&&<p>{rows.length?"没有匹配的授权":"当前项目暂无授权"}</p>}
    {Array.from(new Set(visible.map(g=>g.pluginId)),id=>{
      const all=rows.filter(g=>g.pluginId===id),enabled=all[0].enabled;
      return <article className="plugin-row" key={id}>
        <div className="op-line"><strong>{name(id)}<small>{enabled?"生效中":"已暂停"} · {all.length} 项</small></strong>
          <button className="ui-button" onClick={()=>void save(all,id)}>{enabled?"暂停":"恢复"}此插件授权</button></div>
        {visible.filter(g=>g.pluginId===id).map(g=><div className="op-line" key={g.id}>
          {batch&&<input aria-label={g.windowName+" "+g.tool} type="checkbox" checked={picked.includes(g.id)} onChange={e=>pick(e.target.checked?[...picked,g.id]:picked.filter(k=>k!==g.id))}/>}
          <div><Purpose item={g}/><small>{g.profile||"默认配置"} · {g.windowName} · {g.windowId.slice(0,8)}</small></div>
          {!batch&&<button className="ui-button" onClick={()=>void save([g])}>撤销</button>}
        </div>)}
      </article>;
    })}
  </fieldset>;
}
