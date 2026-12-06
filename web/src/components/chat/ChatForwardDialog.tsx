import { useEffect, useRef, useState } from "react";
import { request } from "../../services/api";
import { canSendChat } from "../../store/workbenchStore";
import type { ChatPost, ChatTarget } from "./chatModel";

export function ChatForwardDialog({topic,post,targets,onClose,onSent}:{
  topic:string; post:ChatPost; targets:ChatTarget[]; onClose:()=>void; onSent:()=>void;
}) {
  const dialog=useRef<HTMLDialogElement>(null);
  const attempt=useRef<string|undefined>(undefined);
  const submitting=useRef(false);
  const [selected,setSelected]=useState<string[]>([]);
  const [query,setQuery]=useState("");
  const [error,setError]=useState("");
  const [busy,setBusy]=useState(false);
  useEffect(()=>{dialog.current?.showModal();},[]);
  const textOnly=post.attachments.length===0&&post.text.length<=8000;
  const choices=[...new Map(targets.filter(target=>!target.referenceOnly&&(target.kind!=="human"||textOnly))
    .map(target=>[target.key,target])).values()];
  const chosen=choices.filter(target=>selected.includes(target.key));
  const matches=choices.filter(target=>[target.name,target.detail,target.groupName].some(value=>
    value?.toLocaleLowerCase().includes(query.trim().toLocaleLowerCase())));

  function toggle(target:ChatTarget) {
    attempt.current=undefined;
    setError("");
    setSelected(current=>{
      if(current.includes(target.key))return current.filter(key=>key!==target.key);
      if(target.kind==="human")return [target.key];
      return [...current.filter(key=>choices.find(choice=>choice.key===key)?.kind!=="human"),target.key];
    });
  }

  async function send() {
    if(!chosen.length||submitting.current||!canSendChat(topic))return;
    submitting.current=true;
    setBusy(true);
    setError("");
    attempt.current??=Array.from(crypto.getRandomValues(new Uint8Array(16)),byte=>byte.toString(16).padStart(2,"0")).join("");
    try {
      await request("/topics/"+topic+"/chat/"+encodeURIComponent(post.id)+"/forward",{method:"POST",body:{
        requestId:attempt.current,targets:chosen.filter(target=>target.kind!=="human").map(target=>target.key),
        humanPeer:chosen.find(target=>target.kind==="human")?.key
      }});
      onSent();
      dialog.current?.close();
    } catch (cause) {setError((cause as Error).message);}
    finally {submitting.current=false;setBusy(false);}
  }

  return <dialog ref={dialog} className="ui-dialog ui-dialog--small chat-forward-dialog" aria-labelledby="chat-forward-title"
    onClose={onClose} onCancel={event=>{if(submitting.current)event.preventDefault();}}>
    <form onSubmit={event=>{event.preventDefault();void send();}}>
      <header className="dialog-header"><h2 id="chat-forward-title">转发消息</h2></header>
      <div className="ui-dialog-body chat-forward-body">
        <label className="ui-field">收件人<input type="search" value={query} onChange={event=>setQuery(event.target.value)}/></label>
        <fieldset className="chat-forward-list" aria-label="可发送收件人" disabled={busy}>
          {matches.map(target=><label key={target.key}>
            <input type="checkbox" checked={selected.includes(target.key)} onChange={()=>toggle(target)}
              disabled={chosen.length>=50&&!selected.includes(target.key)}/>
            <span>{target.name}{target.detail&&<small>{target.detail}</small>}</span>
          </label>)}
          {!matches.length&&<p className="chat-empty">{query?"没有匹配的收件人":"暂无可发送的收件人"}</p>}
        </fieldset>
        {post.attachments.length>0&&<small>随消息转发 {post.attachments.length} 个附件</small>}
        {error&&<p className="form-error" role="alert">{error}</p>}
      </div>
      <footer className="ui-dialog-footer">
        <button type="button" className="button" disabled={busy} onClick={()=>dialog.current?.close()}>取消</button>
        <button type="submit" className="button primary" disabled={!chosen.length||busy}>{busy?"转发中…":"确认转发"}</button>
      </footer>
    </form>
  </dialog>;
}
