import { WorkspaceIcon } from "../layout/WorkspaceIcon";
import type { ChatDraft } from "./chatDraft";

export function DraftAttachments({draft,busy,update,setError,stopVoice}:{
  draft:ChatDraft;busy:boolean;update:(draft:ChatDraft)=>void;setError:(message:string)=>void;stopVoice:()=>void;
}) {
  const paths=draft.projectPaths??[];
  return <>
    {(paths.length>0 || draft.files.length>0 || (draft.reusedAttachments?.length??0)>0) &&
    <div className="chat-chips" aria-label="待发送的引用与附件">
      {paths.map(path=><button key={path} className="chat-chip" type="button" disabled={busy} title={path} aria-label={"移除引用 "+path}
        onClick={()=>{stopVoice();update({...draft,requestId:undefined,projectPaths:paths.filter(p=>p!==path)});}}>
        <WorkspaceIcon name="docs"/>引用 · <span className="chat-chip-text">{path}</span> <span aria-hidden="true">×</span></button>)}
      {(draft.reusedAttachments??[]).map(item=>
        <button type="button" key={"reuse:"+item.key} className="chat-chip" data-expired={item.expired||undefined} disabled={busy}
          title={item.expired ? `移除已过期附件 ${item.name}` : `移除复用附件 ${item.name}`} onClick={()=>{
          const nextReused=(draft.reusedAttachments??[]).filter(a=>a.key!==item.key);
          update({...draft,reusedAttachments:nextReused.length?nextReused:undefined,reuseFrom:nextReused.length?draft.reuseFrom:undefined,requestId:undefined});
          if (!nextReused.some(a=>a.expired)) setError("");
        }}><WorkspaceIcon name="attachment"/><span className="chat-chip-text">{item.name}</span> <small>{item.expired?"已过期，请移除":"复用"}</small> <span aria-hidden="true">×</span></button>)}
      {draft.files.map((file,index)=>
        <button type="button" key={index} className="chat-chip" disabled={busy} title={"移除 "+file.name} onClick={()=>
          update({...draft,files:draft.files.filter((_,i)=>i!==index),requestId:undefined})}><WorkspaceIcon name="attachment"/><span className="chat-chip-text">{file.name}</span> <span aria-hidden="true">×</span></button>)}
    </div>}
  </>;
}
