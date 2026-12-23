import {ApiDownload} from "../PortalMedia";
import { useEffect, useState } from "react";
import { request } from "../../services/api";
import type { FileView } from "./workspaceFiles";
import { PreviewTitleBar, formatLocalPath } from "./PreviewTitleBar";
import RichPreview from "./RichPreview";
import CodeText from "./CodeText";
import { MarkdownBody } from "./MarkdownBody";

export interface ChatFileSelection {
  selected:string;
  files:{name:string;key:string;route:string;project?:string;path?:string}[];
}

export default function ChatFilePreview({selection}:{selection:ChatFileSelection}) {
  const [preview,setPreview]=useState(true);
  const [selected,select]=useState(selection.selected);
  const [file,setFile]=useState<FileView>();
  const [readyRoute,ready]=useState("");
  const [error,setError]=useState("");
  useEffect(()=>{select(selection.selected);setPreview(true);},[selection]);
  const entry=selection.files.find(f=>f.key===selected)??selection.files[0];
  useEffect(()=>{
    if(!entry)return;
    setFile(undefined);ready("");setError("");
    const controller=new AbortController();
    request<FileView>(entry.route+"?view=text",{signal:controller.signal}).then(value=>{if(!controller.signal.aborted){setFile(value);ready(entry.route);}})
      .catch(e=>{if(!controller.signal.aborted)setError(e.message);});
    return ()=>controller.abort();
  },[entry?.route]);
  if(!entry)return null;
  const displayPath=file?.fullPath||(entry.project&&entry.path?formatLocalPath(entry.project,entry.path):entry.path||entry.name);
  return <section data-voice-preview={readyRoute} data-preview={preview} className="docs-workspace" aria-label="群聊附件">
    <nav aria-label="本条消息的附件">{selection.files.map(f=><button key={f.key} type="button" title={f.path||f.name}
      aria-current={f.key===entry.key?"page":undefined} onClick={()=>{select(f.key);setPreview(true);}}><span>{f.name}</span></button>)}</nav>
    <div className="code-workspace">
      <button type="button" className="preview-back ui-button ui-button--ghost" onClick={()=>setPreview(false)}>← 返回列表</button>
      <PreviewTitleBar path={displayPath} openFolderRoute={entry.route+"/open-folder"}>
        {entry.project&&entry.path&&<button type="button" onClick={()=>window.dispatchEvent(new CustomEvent("ff:locate-file",
          {detail:{project:entry.project,path:entry.path}}))}>在文件中定位</button>}
        <ApiDownload className="attachment-link" href={"/api"+entry.route} download={entry.name}>下载附件</ApiDownload>
      </PreviewTitleBar>
      {!file?<p className="inspector-empty" role="status">{error||"正在打开附件…"}</p>:
       file.kind==="text"?(/\.md$/i.test(file.path)?<article className="markdown-preview"><MarkdownBody content={file.content??""}/></article>
         :<CodeText path={file.path} content={file.content??""}/>)
       :<RichPreview file={file} url={"/api"+entry.route+"?view=inline"}/>}
    </div>
  </section>;
}
