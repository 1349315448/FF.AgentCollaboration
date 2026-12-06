import { useEffect, useRef, useState, type FormEvent } from "react";
import { request } from "../../services/api";
import { confirmAction } from "../../services/feedback";
import { secretCatalog, secretFileSize, secretUpload, type SecretKind, type SecretMetadata } from "../../services/secrets";
import { fullControlWorkbench } from "../../services/workbenchPage";
import { SecretFileField } from "../common/SecretFileField";

export function SecretSettings() {
  const [catalog,setCatalog]=useState<{secrets:SecretMetadata[];projects:string[]}>();
  const [error,setError]=useState("");
  const [editing,setEditing]=useState<SecretMetadata|null>();
  const [scope,setScope]=useState<"global"|"project">("global");
  const [kind,setKind]=useState<SecretKind>("text");
  const [file,setFile]=useState<File|null>(null);
  const fileInput=useRef<HTMLInputElement>(null);
  const [busy,setBusy]=useState(false);
  useEffect(()=>{
    if(!fullControlWorkbench) return;
    const controller=new AbortController();
    void secretCatalog(controller.signal).then(setCatalog,error=>{
      if(!controller.signal.aborted) setError(error.message);
    });
    return ()=>controller.abort();
  },[]);

  function edit(secret:SecretMetadata|null) {
    setError("");setScope(secret?.scope??"global");setKind(secret?.kind??"text");setFile(null);setEditing(secret);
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
          kind,description:fields.get("description"),value:kind==="text"?fields.get("value"):undefined,revision:editing?.revision},
          kind==="file"?file:null)
      });
      setCatalog(current=>current && {...current,secrets:[...current.secrets.filter(item=>item.id!==next.id),next]});
      setEditing(undefined);
    } catch(error) {setError((error as Error).message);}
    finally {
      const password=form.elements.namedItem("value");
      if(password instanceof HTMLInputElement) password.value="";
      if(input) {input.value="";input.setCustomValidity("");}
      setFile(null);
      setBusy(false);
    }
  }

  async function remove(secret:SecretMetadata) {
    if(!await confirmAction(`删除密钥 ${secret.name}？使用它的工具将被停止。`,{danger:true})) return;
    setBusy(true);setError("");
    try {
      await request(`/secrets/${secret.id}?revision=${secret.revision}`,{method:"DELETE"});
      setCatalog(current=>current && {...current,secrets:current.secrets.filter(item=>item.id!==secret.id)});
      if(editing?.id===secret.id) setEditing(undefined);
    } catch(error) {setError((error as Error).message);}
    finally {setBusy(false);}
  }

  if(!fullControlWorkbench) return <p>请在本机或已绑定的远程工作台管理密钥。</p>;
  const projectPaths=new Set(catalog?.projects??[]);
  for(const secret of catalog?.secrets??[]) if(secret.projectPath) projectPaths.add(secret.projectPath);
  const groups=[{path:null,name:"全局密钥"},...[...projectPaths].map(path=>({path,name:path}))];
  return <section className="secret-settings">
    <h3>密钥管理</h3>
    <p>托管 stdio MCP 的环境变量支持 <code>{"${secret:密钥名}"}</code> 和 <code>{"${secretFile:密钥名}"}</code>。同名时优先使用项目密钥。</p>
    <button type="button" className="ui-button ui-button--primary ui-button--compact" disabled={busy||!catalog} onClick={()=>edit(null)}>新增密钥</button>
    {editing!==undefined && <form key={editing?.id??"new"} className="secret-form" onSubmit={save} autoComplete="off" aria-label={editing?"编辑密钥":"新增密钥"}>
      <label className="ui-field">名称<input name="name" required maxLength={64} pattern={"[A-Za-z0-9_\\-]{1,64}"} defaultValue={editing?.name} readOnly={!!editing}/></label>
      <fieldset className="secret-kind" disabled={!!editing||busy}>
        <legend>类型</legend>
        <label><input type="radio" name="kind" checked={kind==="text"} onChange={()=>{setKind("text");setFile(null);}}/>文本</label>
        <label><input type="radio" name="kind" checked={kind==="file"} onChange={()=>{setKind("file");setFile(null);}}/>文件</label>
      </fieldset>
      <label className="ui-field">范围<select value={scope} disabled={!!editing} onChange={event=>setScope(event.target.value as typeof scope)}>
        <option value="global">全局</option><option value="project">项目</option>
      </select></label>
      {scope==="project" && <label className="ui-field">项目<select name="project" required disabled={!!editing} defaultValue={editing?.projectPath??""}>
        <option value="">选择项目</option>{catalog?.projects.map(project=><option key={project} value={project}>{project}</option>)}
      </select></label>}
      <label className="ui-field">用途<input name="description" maxLength={512} defaultValue={editing?.description??""}/></label>
      {kind==="file" ? <SecretFileField input={fileInput} file={file} update={setFile} required={!editing} disabled={busy}/> :
      <label className="ui-field">文本密钥<input type="password" name="value" autoComplete="new-password" maxLength={16384}
        required={!editing} placeholder={editing?"留空保留原值":undefined}/></label>
      }
      <div className="secret-actions"><button className="ui-button ui-button--primary ui-button--compact" disabled={busy}>保存密钥</button>
        <button type="button" className="ui-button ui-button--ghost ui-button--compact" disabled={busy} onClick={()=>setEditing(undefined)}>取消</button></div>
    </form>}
    {error && <p className="form-error" role="alert">{error}</p>}
    {!catalog&&!error && <p role="status">正在读取密钥目录…</p>}
    {catalog && groups.map(group=>{
      const secrets=catalog.secrets.filter(secret=>(secret.projectPath??null)===group.path);
      if(group.path&&!secrets.length) return null;
      return <section className="secret-group" key={group.path??"global"} aria-label={group.name}>
        <h4>{group.name}</h4>
        {!secrets.length && <p>暂无密钥</p>}
        {secrets.map(secret=><div className="secret-row" key={secret.id}>
          <div><div><strong>{secret.name}</strong> <span className="secret-kind-badge">{secret.kind==="file"?"文件":"文本"}</span></div>
            {secret.kind==="file"&&<small>{secret.fileName} · {secretFileSize(secret.byteSize??0)}</small>}
            {secret.description&&<small>{secret.description}</small>}</div>
          <div className="secret-actions"><button type="button" className="text-button" disabled={busy} onClick={()=>edit(secret)}>编辑</button>
            <button type="button" className="text-button delete-confirm" disabled={busy} onClick={()=>void remove(secret)}>删除</button></div>
        </div>)}
      </section>;
    })}
  </section>;
}
