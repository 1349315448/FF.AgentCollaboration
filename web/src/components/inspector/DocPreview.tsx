import { memo, useEffect, useState } from "react";
import {MailDetail} from "./MailDetail";
import { MarkdownBody } from "./MarkdownBody";
import { request } from "../../services/api";
import { WorkspaceIcon } from "../layout/WorkspaceIcon";
import { PreviewTitleBar, formatLocalPath } from "./PreviewTitleBar";
import { fileUrl, workspaceUrl, type FileView } from "./workspaceFiles";

interface Doc {id:string;name:string;path:string}
const readme:Doc={id:"readme",name:"README.md",path:"README.md"};
export default memo(function DocPreview({project,topic,revision,initial}:{project:string;topic?:string;revision?:string;initial:string}) {
  const [preview,setPreview]=useState(!!initial);
  const [docs,setDocs]=useState<Doc[]>([]), [active,select]=useState(initial||"readme");
  const [body,setBody]=useState(""), [fullPath,setFullPath]=useState(""), [error,setError]=useState(""), [listError,setListError]=useState("");
  useEffect(()=>{
    if (!topic) { setDocs([]); return; }
    const control=new AbortController();
    request<Doc[]>(workspaceUrl("documents",{topic}),{signal:control.signal})
      .then(rows=>{if(!control.signal.aborted){setDocs(rows);setListError("");}})
      .catch(e=>{if(!control.signal.aborted)setListError(e.message);});
    return ()=>control.abort();
  },[topic,revision]);
  useEffect(()=>{if(initial) {select(initial);setPreview(true);}},[initial]);
  useEffect(()=>{
    const control=new AbortController();
    setBody("");setFullPath("");setError("");
    if(active.startsWith("message:") || active.startsWith("peer:")) return ()=>control.abort();
    const route=active==="readme"?fileUrl(project,"README.md"):workspaceUrl("documents/"+active,{topic:topic??""});
    request<FileView>(route,{signal:control.signal}).then(f=>{
      if (control.signal.aborted) return;
      setFullPath(f.fullPath??"");
      if (f.kind==="text") setBody(f.content??"");
      else setError(f.kind==="large"?"文档超过 512 KB，无法预览":"文档无法显示为文本");
    }).catch(e=>{if (!control.signal.aborted) setError(active==="readme" && e.status===404?"项目中没有 README.md":e.message);});
    return ()=>control.abort();
  },[project,topic,active]);
  const isMail=active.startsWith("message:") || active.startsWith("peer:");
  const activeDoc=[readme,...docs].find(d=>d.id===active);
  const displayPath=fullPath||(active==="readme"?formatLocalPath(project,"README.md"):activeDoc?.path||activeDoc?.name||"");
  const openRoute=active==="readme"?workspaceUrl("open-folder",{project,path:"README.md"}):workspaceUrl("documents/"+active+"/open-folder",{topic:topic??""});
  return <div data-preview={preview} className="docs-workspace"><nav aria-label="话题文档">
    {[readme,...docs].map(doc=><button key={doc.id} title={doc.path} aria-current={active===doc.id?"page":undefined} onClick={()=>{select(doc.id);setPreview(true);}}><WorkspaceIcon name="docs"/><span>{doc.name}</span></button>)}
  {listError && <p role="alert">{listError}</p>}</nav><div className="code-workspace">
      <button type="button" className="preview-back ui-button ui-button--ghost" onClick={()=>setPreview(false)}>← 返回列表</button>
    {!isMail && !error && <PreviewTitleBar path={displayPath} openFolderRoute={openRoute}/>}
    <article className="markdown-preview" aria-label="文档预览">
      {isMail?<MailDetail key={active} reference={active}/>:error?<p role="status">{error}</p>:<MarkdownBody content={body}/>}
    </article>
  </div></div>;
});
