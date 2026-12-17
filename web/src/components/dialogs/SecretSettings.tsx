import { useEffect, useRef, useState, type FormEvent } from "react";
import { request } from "../../services/api";
import { confirmAction } from "../../services/feedback";
import { secretCatalog, secretFileSize, secretUpload, type SecretKind, type SecretMetadata } from "../../services/secrets";
import { fullControlWorkbench } from "../../services/workbenchPage";
import { SecretFileField } from "../common/SecretFileField";
import { SecretValueInput } from "../common/SecretValueInput";
import { RevealSecret } from "./RevealSecret";
import { PanelLoading } from "../common/PanelLoading";

export function SecretSettings() {
  const [catalog,setCatalog]=useState<{secrets:SecretMetadata[];projects:string[];plainValues:Record<string,string>}>();
  const [error,setError]=useState("");
  const [attempt,retry]=useState(0);
  const [editing,setEditing]=useState<SecretMetadata|null>();
  const [scope,setScope]=useState<"global"|"project">("global");
  const [kind,setKind]=useState<SecretKind>("text");
  const [file,setFile]=useState<File|null>(null);
  const [plain,setPlain]=useState(false);
  const [reveal,setReveal]=useState<SecretMetadata>();
  const [showValue,setShowValue]=useState(false);
  const fileInput=useRef<HTMLInputElement>(null);
  const [busy,setBusy]=useState(false);
  useEffect(()=>{
    if(!fullControlWorkbench) return;
    const controller=new AbortController();
    void secretCatalog(controller.signal).then(setCatalog,error=>{
      if(!controller.signal.aborted) setError(error.message);
    });
    return ()=>controller.abort();
  },[attempt]);

  function edit(secret:SecretMetadata|null) {
    setError("");setScope(secret?.scope??"global");setKind(secret?.kind??"text");setFile(null);setShowValue(false);setPlain(!!secret?.plain);setReveal(undefined);setEditing(secret);
  }
  function closeEditor() {
    setShowValue(false);
    setEditing(undefined);
  }

  async function save(event:FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const form=event.currentTarget;
    const fields=new FormData(form);
    const input=fileInput.current;
    setBusy(true);setError("");
    try {
      const next=await request<SecretMetadata>(editing?`/secrets/${editing.id}`:"/secrets",{
        method:editing?"PUT":"POST",body:secretUpload({name:fields.get("name"),scope,projectPath:fields.get("project"),
          kind,plain,description:fields.get("description"),value:kind==="text"?fields.get("value"):undefined,revision:editing?.revision},
          kind==="file"?file:null)
      });
      const value=next.plain?String(fields.get("value")):null;
      setCatalog(current=>current && {...current,secrets:[...current.secrets.filter(item=>item.id!==next.id),next],
        plainValues:value===null?current.plainValues:{...current.plainValues,[next.id]:value}});
      closeEditor();
    } catch(error) {setError((error as Error).message);}
    finally {
      const password=form.elements.namedItem("value");
      if(password instanceof HTMLInputElement) password.value="";
      if(input) {input.value="";input.setCustomValidity("");}
      setFile(null);
      setShowValue(false);
      setBusy(false);
    }
  }

  async function remove(secret:SecretMetadata) {
    if(!await confirmAction(`删除密钥 ${secret.name}？使用它的工具将被停止。`,{danger:true})) return;
    setBusy(true);setError("");
    try {
      await request(`/secrets/${secret.id}?revision=${secret.revision}`,{method:"DELETE"});
      setCatalog(current=>{
        if(!current) return current;
        const plainValues={...current.plainValues};
        delete plainValues[secret.id];
        return {...current,plainValues,secrets:current.secrets.filter(item=>item.id!==secret.id)};
      });
      if(editing?.id===secret.id) setEditing(undefined);
    } catch(error) {setError((error as Error).message);}
    finally {setBusy(false);}
  }

  if(!fullControlWorkbench) return <p>请在本机或已绑定的远程工作台管理密钥。</p>;
  if(!catalog) return <PanelLoading error={error} retry={()=>{setError("");retry(n=>n+1);}}/>;
  const projectPaths=new Set(catalog?.projects??[]);
  for(const secret of catalog?.secrets??[]) if(secret.projectPath) projectPaths.add(secret.projectPath);
  const shortName=(path:string)=>path.split(/[\\/]/).filter(Boolean).at(-1)??path;
  const groups=[{path:null,name:"全局",subtitle:null as string|null},
    ...[...projectPaths].map(path=>({path,name:shortName(path),subtitle:path}))];
  return <section className="secret-settings">
    <header className="secret-heading">
      <div>
        <h3>变量配置</h3>
        <p className="secret-subtitle">在托管 stdio MCP 中用 <code>{"${secret:名称}"}</code> 或 <code>{"${secretFile:名称}"}</code> 引用，同名优先项目密钥。</p>
      </div>
      <button type="button" className="ui-button ui-button--primary ui-button--compact" disabled={busy||!catalog} onClick={()=>edit(null)}>新增变量</button>
    </header>
    {editing!==undefined && <form key={editing?.id??"new"} className="secret-form secret-form-card" onSubmit={save} autoComplete="off" aria-label={editing?"编辑变量":"新增变量"}>
      <div className="secret-form-head">
        <strong>{editing?"编辑变量":"新增变量"}</strong>
        <button type="button" className="text-button" disabled={busy} onClick={closeEditor}>收起</button>
      </div>
      <div className="secret-form-grid">
        <label className="ui-field">名称<input name="name" required maxLength={64} pattern={"[A-Za-z0-9_\\-]{1,64}"} defaultValue={editing?.name} readOnly={!!editing} placeholder="如 GITHUB_TOKEN"/></label>
        <label className="ui-field">范围<select value={scope} disabled={!!editing} onChange={event=>setScope(event.target.value as typeof scope)}>
          <option value="global">全局</option><option value="project">项目</option>
        </select></label>
      </div>
      <div className="secret-form-grid">
        <fieldset className="secret-kind" disabled={!!editing||busy}>
          <legend>类型</legend>
          <label><input type="radio" name="kind" checked={kind==="text"&&!plain} onChange={()=>{setKind("text");setPlain(false);setFile(null);setShowValue(false);}}/>加密密钥</label>
          <label><input type="radio" name="kind" checked={plain} onChange={()=>{setKind("text");setPlain(true);setFile(null);setShowValue(false);}}/>明文变量</label>
          <label><input type="radio" name="kind" checked={kind==="file"} onChange={()=>{setKind("file");setPlain(false);setFile(null);setShowValue(false);}}/>文件</label>
        </fieldset>
        {scope==="project" && <label className="ui-field">项目<select name="project" required disabled={!!editing} defaultValue={editing?.projectPath??""}>
          <option value="">选择项目</option>{catalog?.projects.map(project=><option key={project} value={project}>{project}</option>)}
        </select></label>}
      </div>
      <label className="ui-field">用途<input name="description" maxLength={512} defaultValue={editing?.description??""} placeholder="可选备注，方便识别用途"/></label>
      {kind==="file" ? <SecretFileField input={fileInput} file={file} update={setFile} required={!editing} disabled={busy}/> :
      plain ? <label className="ui-field">变量值
        <textarea name="value" maxLength={16384} required rows={2} spellCheck={false} disabled={busy}
          defaultValue={editing?catalog.plainValues[editing.id]:""} placeholder="列表直接显示，请勿填写密码或令牌"/>
        <small>明文变量会直接显示在列表中。敏感信息请用加密密钥。</small>
      </label> : <SecretValueInput required={!editing} disabled={busy} revealed={showValue} onRevealedChange={setShowValue}
        placeholder={editing?"留空保留原值（仅显示本次输入）":"输入密钥内容（保存后凭锁屏码查看）"}/>
      }
      <div className="secret-actions secret-form-actions">
        <button type="button" className="ui-button ui-button--ghost ui-button--compact" disabled={busy} onClick={closeEditor}>取消</button>
        <button className="ui-button ui-button--primary ui-button--compact" disabled={busy}>{plain?"保存变量":"保存密钥"}</button>
      </div>
    </form>}
    {reveal && <RevealSecret key={reveal.id} secret={reveal} close={()=>setReveal(undefined)}/>}
    {error && <p className="form-error" role="alert">{error}</p>}
    {!catalog&&!error && <p role="status">正在读取密钥目录…</p>}
    {catalog && groups.map(group=>{
      const secrets=catalog.secrets.filter(secret=>(secret.projectPath??null)===group.path);
      if(group.path&&!secrets.length) return null;
      return <section className="secret-group" key={group.path??"global"} aria-label={group.subtitle??group.name}>
        <header className="secret-group-head">
          <div className="secret-group-title">
            <h4>{group.name}</h4>
            {group.subtitle&&<small title={group.subtitle}>{group.subtitle}</small>}
          </div>
          <span className="secret-count">{secrets.length} 项</span>
        </header>
        {!secrets.length && <p className="secret-empty">暂无密钥</p>}
        {secrets.map(secret=><div className="secret-row" key={secret.id}>
          <div className="secret-row-main">
            <div className="secret-row-title">
              <strong>{secret.name}</strong>
              <span className="secret-kind-badge" data-kind={secret.kind}>{secret.kind==="file"?"文件":secret.plain?"明文变量":"加密密钥"}</span>
            </div>
            {secret.plain && <code className="plain-variable">{catalog.plainValues[secret.id]}</code>}
            {(secret.kind==="file"||secret.description)&&<small>
              {secret.kind==="file"?`${secret.fileName} · ${secretFileSize(secret.byteSize??0)}`:""}
              {secret.kind==="file"&&secret.description?" · ":""}
              {secret.description??""}
            </small>}
          </div>
          <div className="secret-actions">
            {secret.kind==="text" && !secret.plain && <button type="button" className="text-button"
              disabled={busy} onClick={()=>setReveal(secret)}>临时查看</button>}
            <button type="button" className="text-button" disabled={busy} onClick={()=>edit(secret)}>编辑</button>
            <button type="button" className="text-button delete-confirm" disabled={busy} onClick={()=>void remove(secret)}>删除</button></div>
        </div>)}
      </section>;
    })}
  </section>;
}
