import { useEffect, useId, useRef, useState, type FormEvent } from "react";
import { useWorkbench, type Agent, type Topic } from "../../store/workbenchStore";
import { fullControlWorkbench } from "../../services/workbenchPage";
import { projectKey } from "../../services/navigation";
import {
  configurePlugin, exportPlugin, installPlugin, pluginCatalog, pluginToolGrants, previewPlugin, requestPluginSecret, uninstallPlugin,
  type PluginBinding, type PluginCatalog, type PluginPreview, type PluginSummary, type PluginToolGrant,
} from "../../services/plugins";
import "./plugins.css";
import {SettingsTabs} from "./SettingsTabs";
import {GrantList} from "./GrantList";
import { bindingFor,PluginOperations } from "./PluginOperations";
import { PanelLoading } from "../common/PanelLoading";
import { PluginProfiles } from "./PluginProfiles";

type EditorState = {plugin:PluginSummary; preview?:PluginPreview; remove?:boolean};
const emptyBinding=(projectPath:string|null):PluginBinding=>({
  scope:projectPath?"project":"global",projectPath,enabled:false,secrets:{},environment:{},allowedWindows:[],
});
const sameProject=(a:string|null,b:string|null)=>a===b || a!==null && b!==null && projectKey(a)===projectKey(b);
const shortProject=(path:string)=>path.split(/[\\/]/).filter(Boolean).at(-1)??path;
const projectLabel=(path:string)=>shortProject(path)+" · "+path;
const zipLimit=16*1024*1024;

export function PluginSettings() {
  const {snapshot,selectedTopicId}=useWorkbench();
  const topic=snapshot?.topics.find(t=>t.id===selectedTopicId && t.status==="active");
  const project=topic?.project;
  const [tab,setTab]=useState(0);
  const [more,details]=useState("");
  const [managed,manage]=useState("");
  useEffect(()=>{manage("");details("");setEditor(undefined);},[project]);
  const [catalog,setCatalog]=useState<PluginCatalog>();
  const [grants,setGrants]=useState<PluginToolGrant[]>();
  const [grantsError,setGrantsError]=useState("");
  const [editor,setEditor]=useState<EditorState>();
  const [busy,setBusy]=useState(false);
  const [error,setError]=useState("");
  const [note,setNote]=useState("");
  const [refresh,setRefresh]=useState(0);
  const input=useRef<HTMLInputElement>(null);

  useEffect(()=>{
    if(!fullControlWorkbench) return;
    const controller=new AbortController();
    setError("");
    setGrantsError("");
    void pluginCatalog(project,controller.signal).then(data=>{
      if(!controller.signal.aborted) setCatalog(data);
    },failure=>{if(!controller.signal.aborted) setError(failure.message);});
    void pluginToolGrants(controller.signal).then(rows=>{
      if(!controller.signal.aborted) setGrants(rows);
    },failure=>{if(!controller.signal.aborted) setGrantsError(failure.message);});
    return ()=>controller.abort();
  },[project,refresh]);

  async function run(action:()=>Promise<void>) {
    setBusy(true);setError("");setNote("");
    try { await action(); }
    catch(failure) {setError((failure as Error).message);}
    finally {setBusy(false);}
  }

  if(!fullControlWorkbench) return <p>请在本机或已绑定的远程工作台管理插件。</p>;
  if(!catalog) return <PanelLoading error={error} retry={()=>{setRefresh(n=>n+1);}}/>;
  const rows=(grants??[]).filter(g=>sameProject(g.project,project??null));
  const selected=catalog.plugins.find(p=>p.manifest.id===managed);
  if(selected&&project)return <section className="plugin-settings">
    <PluginOperations key={project+managed+selected.revision} plugin={selected} project={project} back={()=>{manage("");setRefresh(n=>n+1);}}
      saved={()=>{setNote("操作授权已保存");setRefresh(n=>n+1);}}/>
  </section>;
  return <section className="plugin-settings">
    {grantsError&&<p role="alert">{grantsError}</p>}
    <header className="plugin-heading">
      <div>
        <h3>插件管理</h3>
        <p className="plugin-subtitle" title={project}>当前项目 · {project?shortProject(project):"请先选择项目"}</p>
      </div>
      <div className="plugin-actions">
        <input ref={input} type="file" accept=".zip,application/zip" aria-label="选择插件 ZIP" hidden onChange={event=>{
          const file=event.currentTarget.files?.[0];
          event.currentTarget.value="";
          if(!file) return;
          if(file.size<1 || file.size>zipLimit) {setError("请选择非空且不超过 16 MiB 的 ZIP 文件");return;}
          void run(async ()=>{
            const preview=await previewPlugin(file,project);
            setEditor({plugin:preview.catalog,preview});
          });
        }}/>
        <button type="button" className="ui-button ui-button--primary ui-button--compact" disabled={busy||!catalog} onClick={()=>input.current?.click()}>导入插件</button>
        <button type="button" className="ui-button ui-button--ghost ui-button--compact" disabled={busy} onClick={()=>setRefresh(n=>n+1)}>刷新</button>
      </div>
    </header>
    {error && <p role="alert" className="form-error">{error}</p>}
    {note && <p role="status" className="plugin-status-note">{note}</p>}
    {busy && <p role="status" className="plugin-status-note">正在处理插件…</p>}
    {!catalog&&!error && <p role="status" className="plugin-status-note">正在读取插件列表…</p>}
    <SettingsTabs label="插件管理" titles={["已安装 "+catalog.plugins.length,"已授权 "+rows.length]} index={tab} onSelect={setTab}>
      <>
      {!catalog.plugins.length&&<p>暂无插件，请导入 ZIP。</p>}
      {catalog.plugins.map(plugin=>{
        const m=plugin.manifest,b=bindingFor(plugin,project||"");
        const saved=rows.filter(r=>r.pluginId===m.id);
        const members=snapshot?.windows.map(v=>v.agent).filter(w=>sameProject(w.project,project??null)&&!w.dedicatedReadOnly&&
          (b?.binding.allowedWindows==null||b.binding.allowedWindows.includes(w.id))&&(!m.profiles||b?.binding.profiles?.some(p=>p.allowedWindows.includes(w.id))))??[];
        const active=b?.binding.enabled&&b.status.ready;
        return <article key={m.id} className="plugin-row">
          <div className="plugin-heading"><div className="plugin-title-group"><strong>{m.name}</strong><small>v{m.version}</small></div>
            <span className="plugin-badge" data-state={active?"ready":"idle"}>{active?"已启用":b?.binding.enabled?"待补全":"未启用"}</span></div>
          <p className="plugin-desc">{m.description}</p>
          <div className="op-line"><small>{active&&members.length?members.map(w=>w.name).join("、"):"无可用窗口"}</small>
            <div className="plugin-actions">
              <button type="button" className="ui-button" onClick={()=>setEditor({plugin})}>配置</button>
              {!!m.mcps.length&&<button type="button" className="ui-button op-enter" disabled={!project||!active||!members.length}
                onClick={()=>manage(m.id)}>操作授权 · {saved.length}{saved.some(g=>!g.enabled)?" 已暂停":""}</button>}
              <button className="ui-button" aria-expanded={more===m.id} onClick={()=>details(more===m.id?"":m.id)}>更多 {more===m.id?"⌃":"⌄"}</button>
            </div></div>
          {more===m.id&&<div className="plugin-actions"><small>{m.skills.length} 个 Skill · {m.mcps.length} 个 MCP</small>
            <button className="ui-button" disabled={busy} onClick={()=>void run(()=>exportPlugin(m.id))}>导出 ZIP</button>
            <button className="ui-button ui-button--danger" disabled={busy} onClick={()=>setEditor({plugin,remove:true})}>卸载</button></div>}
        </article>;
      })}
      </>
      {tab===1&&project&&<GrantList key={project} project={project} plugins={catalog.plugins} rows={rows} refresh={()=>setRefresh(n=>n+1)}/>}
    </SettingsTabs>
    {editor && catalog && <PluginDialog editor={editor} catalog={catalog} topic={topic}
      agents={snapshot?.windows.map(view=>view.agent)??[]} dismiss={()=>setEditor(undefined)}
      changed={issues=>{
        setNote(issues.length ? issues.join(" · ") : editor.remove?"插件已卸载":"插件配置已保存");
        setRefresh(n=>n+1);
      }}/>}
  </section>;
}

function PluginDialog({editor,catalog,topic,agents,dismiss,changed}:{
  editor:EditorState; catalog:PluginCatalog; topic?:Topic; agents:Agent[];
  dismiss:()=>void; changed:(issues:string[])=>void;
}) {
  const {plugin,preview,remove}=editor;
  const {manifest,revision}=plugin;
  const dialog=useRef<HTMLDialogElement>(null);
  const title=useId();
  const initialProject=topic?.project??catalog.projects[0]??null;
  const [binding,setBinding]=useState(()=>plugin.bindings.find(entry=>sameProject(entry.binding.projectPath,initialProject))?.binding??emptyBinding(initialProject));
  const [enableOnInstall,setEnableOnInstall]=useState(false);
  const [busy,setBusy]=useState(false);
  const [error,setError]=useState("");
  const [sent,setSent]=useState("");
  const [deleteData,setDeleteData]=useState(false);
  const saved=plugin.bindings.find(item=>sameProject(item.binding.projectPath,binding.projectPath));
  const activeProject=binding.projectPath??topic?.project??null;
  const options=catalog.secrets.filter(secret=>!secret.projectPath || sameProject(secret.projectPath,activeProject));
  const effectiveSecret=(name:string)=>options.find(secret=>!!secret.projectPath && secret.name.toLowerCase()===name.toLowerCase())??
    options.find(secret=>secret.name.toLowerCase()===name.toLowerCase());
  const localAgents=agents.filter(agent=>!agent.dedicatedReadOnly && (!binding.projectPath || sameProject(binding.projectPath,agent.project)));
  const ids=binding.allowedWindows;
  const topicAvailable=!!topic && (!binding.projectPath || sameProject(binding.projectPath,topic.project));
  const savedScope=!!saved && saved.binding===binding;
  const header=remove?"卸载 "+manifest.name:(preview?(preview.upgrade?"预览覆盖升级":"预览安装"):"配置")+" · "+manifest.name;

  useEffect(()=>{
    const element=dialog.current;
    if(!element) return;
    element.showModal();
    return ()=>element.close();
  },[]);

  function selectScope(projectPath:string|null) {
    setBinding(plugin.bindings.find(entry=>sameProject(entry.binding.projectPath,projectPath))?.binding??emptyBinding(projectPath));
    setSent("");
  }

  async function run(action:()=>Promise<void>) {
    setBusy(true);setError("");setSent("");
    try {await action();}
    catch(failure) {setError((failure as Error).message);}
    finally {setBusy(false);}
  }

  function save(event:FormEvent<HTMLFormElement>) {
    event.preventDefault();
    void run(async ()=>{
      const validWindow=(id:string)=>localAgents.some(agent=>agent.id===id);
      const clean={...binding,allowedWindows:ids?.filter(validWindow)??null,
        profiles:manifest.profiles?binding.profiles?.map(row=>({
          ...row,allowedWindows:row.allowedWindows.filter(id=>validWindow(id) && (ids===null || ids.includes(id))),
        })):undefined,secrets:Object.fromEntries(Object.entries(binding.secrets).filter(([key])=>
        manifest.requiredSecrets.some(item=>item.name===key))),environment:Object.fromEntries(Object.entries(binding.environment)
        .filter(([key])=>manifest.requiredEnv.some(item=>item.name===key)))};
      const result=remove ? await uninstallPlugin(manifest.id,revision,deleteData) : preview ?
        await installPlugin(preview.previewId,enableOnInstall?{...clean,enabled:true}:undefined) : await configurePlugin(manifest.id,revision,clean);
      changed(result.issues);
      dialog.current?.close();
    });
  }

  return <dialog ref={dialog} className="ui-dialog plugin-dialog" aria-labelledby={title} onClose={event=>{event.stopPropagation();dismiss();}}
    onCancel={event=>{event.stopPropagation();if(busy) event.preventDefault();}}>
    <form onSubmit={save}>
      <header className="dialog-header">
        <h1 id={title}>{header}</h1>
        <button type="button" className="icon-button" aria-label="关闭插件弹窗" disabled={busy} onClick={()=>dialog.current?.close()}>×</button>
      </header>
      <div className="plugin-dialog-content">
        {remove ? <>
          <p>卸载后会停止插件 MCP，并移除发布的 Skill 与安装文件。</p>
          <label className="plugin-check"><input type="checkbox" checked={deleteData} onChange={event=>setDeleteData(event.target.checked)}/>同时删除插件数据</label>
        </> : <>
          {preview && <section>
            <p>{manifest.version}{manifest.description && " · "+manifest.description}</p>
            {preview.upgrade && <p>覆盖升级会保留插件数据和其他作用域配置。</p>}
            {manifest.profiles && <p>{manifest.profiles.label}按项目配置，每次调用仅注入选中项。</p>}
            <small className="plugin-digest" title={preview.sha256}>SHA-256 {preview.sha256}</small>
            {!!manifest.skills.length && <p>Skills · {preview.skillNames.join("、")}</p>}
            {!enableOnInstall && !!manifest.requiredSecrets.length && <p>所需密钥 · {manifest.requiredSecrets.map(item=>
              item.name+"（"+(item.kind==="file"?"文件":"文本")+"，"+(effectiveSecret(item.name)?.kind===item.kind?"已匹配":"待补全")+"）").join("、")}</p>}
            {!enableOnInstall && !!manifest.requiredEnv.length && <p>环境项 · {manifest.requiredEnv.map(item=>
              item.name+(item.optional?"（选填）":"")).join("、")}</p>}
            {!!manifest.mcps.length && <p>授权后，插件 MCP 会在工作台主机上执行以下命令。</p>}
            {manifest.mcps.map(mcp=><div className="plugin-command" key={mcp.name}>
              <strong>{mcp.name}</strong>
              <pre>{[mcp.command,...mcp.args].map(part=>JSON.stringify(part)).join(" ")}</pre>
              {!!Object.keys(mcp.env).length && <pre>{Object.entries(mcp.env).map(([key,value])=>key+"="+value).join("\n")}</pre>}
            </div>)}
          </section>}
          {preview && <label className="ui-field">导入方式
            <select autoFocus value={enableOnInstall?"project":"platform"} onChange={event=>setEnableOnInstall(event.target.value==="project")}>
              <option value="platform">仅安装到平台</option>
              <option value="project" disabled={!catalog.projects.length}>同时在指定项目启用</option>
            </select>
          </label>}
          {(!preview || enableOnInstall) && <>
          <label className="ui-field">{preview?"启用项目":"项目配置"}
            <select autoFocus={!preview} value={binding.projectPath??""} onChange={event=>selectScope(event.target.value||null)}>
              {catalog.projects.map(project=><option key={project} value={project}>{projectLabel(project)}</option>)}
              {!preview && !manifest.profiles && <option value="">全局配置（可选）</option>}
            </select>
          </label>
          {!preview && <label className="plugin-check"><input type="checkbox" checked={binding.enabled}
            onChange={event=>setBinding({...binding,enabled:event.target.checked})}/>{binding.projectPath?"在此项目启用":"默认在所有项目启用"}</label>}
          {!preview && !binding.projectPath && <small>已保存的项目配置优先于全局默认配置。</small>}
          {!!manifest.requiredSecrets.length && <fieldset>
            <legend>密钥绑定</legend>
            {manifest.requiredSecrets.map(secret=>{
              const selected=binding.secrets[secret.name]??"";
              const alias=selected||secret.name;
              const names=[...new Set(options.filter(item=>item.kind===secret.kind).map(item=>item.name))].sort();
              const available=effectiveSecret(alias);
              const ready=available?.kind===secret.kind;
              return <div key={secret.name} className="plugin-field-row">
                <label className="ui-field">{secret.name} · {secret.kind==="file"?"文件":"文本"}
                  <select value={selected} onChange={event=>{
                    const next={...binding.secrets};
                    if(event.target.value) next[secret.name]=event.target.value;
                    else delete next[secret.name];
                    setBinding({...binding,secrets:next});
                  }}>
                    <option value="">自动匹配同名密钥</option>
                    {selected&&!names.includes(selected) && <option value={selected}>{selected}</option>}
                    {names.map(name=><option key={name} value={name}>{name}</option>)}
                  </select>
                  <small>{ready?"已匹配 "+alias:"待补全"}{secret.description && " · "+secret.description}</small>
                </label>
                {!preview && savedScope && !available && topicAvailable && <button type="button" className="ui-button ui-button--compact" disabled={busy}
                  onClick={()=>void run(async ()=>{
                    await requestPluginSecret(manifest.id,revision,topic!.id,binding.projectPath,secret.name);
                    setSent("已发送至「"+topic!.name+"」");
                  })}>发群聊创建卡片</button>}
              </div>;
            })}
          </fieldset>}
          {!!manifest.requiredEnv.length && <fieldset>
            <legend>环境配置</legend>
            {manifest.requiredEnv.map(item=><label className="ui-field" key={item.name}>{item.name}{item.optional?"（选填）":""}
              <input value={binding.environment[item.name]??item.defaultValue??""} maxLength={8192}
                onChange={event=>setBinding({...binding,environment:{...binding.environment,[item.name]:event.target.value}})}/>
              <small>{item.optional || (binding.environment[item.name]??item.defaultValue??"").trim()?"":"待补全"}{item.description && " "+item.description}</small>
            </label>)}
          </fieldset>}
          {!!manifest.mcps.length && <fieldset>
            <legend>MCP 窗口授权</legend>
            <label className="ui-field">使用范围
              <select value={ids===null?"all":"selected"} onChange={event=>setBinding({...binding,allowedWindows:event.target.value==="all"?null:[]})}>
                <option value="selected">指定 Agent</option>
                <option value="all">当前范围全部 Agent</option>
              </select>
            </label>
            {ids!==null && <div className="plugin-agent-list">
              {localAgents.length===0 && <p>当前范围暂无可授权的 Agent</p>}
              {localAgents.map(agent=><label className="plugin-check" key={agent.id}>
                <input type="checkbox" checked={ids.includes(agent.id)} onChange={event=>setBinding({
                  ...binding,allowedWindows:event.target.checked?[...ids,agent.id]:ids.filter(id=>id!==agent.id),
                })}/>
                {agent.name} · {agent.engine}
              </label>)}
            </div>}
            {ids?.length===0 && <small>当前未授权 MCP 使用窗口。</small>}
          </fieldset>}
          {manifest.profiles && binding.projectPath && <PluginProfiles key={binding.projectPath} schema={manifest.profiles}
            rows={binding.profiles??[]}
            agents={localAgents.filter(agent=>ids===null || ids.includes(agent.id))}
            secrets={options.filter(item=>effectiveSecret(item.name)?.id===item.id)}
            change={profiles=>setBinding({...binding,profiles})}/>}
          </>}
        </>}
        {error && <p className="form-error" role="alert">{error}</p>}
        {sent && <p role="status">{sent}</p>}
      </div>
      <footer className="plugin-actions plugin-dialog-actions">
        <button type="button" className="ui-button" autoFocus={remove} disabled={busy} onClick={()=>dialog.current?.close()}>取消</button>
        <button className={"ui-button "+(remove?"ui-button--danger":"ui-button--primary")} disabled={busy}>
          {busy?"处理中…":remove?"卸载":preview?(enableOnInstall?"安装并启用":"安装到平台"):"保存配置"}
        </button>
      </footer>
    </form>
  </dialog>;
}
