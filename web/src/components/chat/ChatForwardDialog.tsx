import { useId, useRef, useState } from "react";
import { request } from "../../services/api";
import { canSendChat } from "../../store/workbenchStore";
import { MemberPicker } from "./ComposerPicker";
import type { ChatPost, ChatTarget } from "./chatModel";

export function ChatForwardDialog({topic,post,targets,onClose,onSent}:{
  topic:string; post:ChatPost; targets:ChatTarget[]; onClose:()=>void; onSent:()=>void;
}) {
  const listId=useId();
  const attempt=useRef<string|undefined>(undefined);
  const submitting=useRef(false);
  const [selected,setSelected]=useState<string[]>([]);
  const [active,setActive]=useState(0);
  const [error,setError]=useState("");
  const [busy,setBusy]=useState(false);
  const textOnly=post.attachments.length===0&&post.text.length<=8000;
  const choices=[...new Map(targets.filter(target=>!target.referenceOnly&&(target.kind!=="human"||textOnly))
    .map(target=>[target.key,target])).values()];
  const chosen=choices.filter(target=>selected.includes(target.key));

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
      onClose();
    } catch (cause) {setError((cause as Error).message);}
    finally {submitting.current=false;setBusy(false);}
  }

  function composeWithNote() {
    if(!chosen.length||busy||!canSendChat(topic))return;
    const raw=post.text.replace(/\s+/g," ").trim();
    const summary=raw.slice(0,48)+(raw.length>48?"…":"")||(post.attachments.length?`[${post.attachments.length} 个附件]`:"原消息");
    window.dispatchEvent(new CustomEvent("ff:chat-forward-compose",{detail:{
      topic,postId:post.id,summary,attachmentCount:post.attachments.length,
      targets:chosen.filter(target=>target.kind!=="human").map(target=>target.key),
      humanPeer:chosen.find(target=>target.kind==="human")?.key,
      recipientLabel:chosen.map(target=>target.name).join("、")
    }}));
    onClose();
  }

  return <MemberPicker
    id={listId}
    marker="@"
    title="转发消息"
    presentation="sheet"
    choices={choices}
    active={active}
    setActive={setActive}
    selectedKeys={selected}
    maxSelected={50}
    disabled={busy}
    choose={toggle}
    close={onClose}
    footer={<div className="chat-forward-footer">
      <div className="chat-forward-meta">
        {post.attachments.length>0&&<small>随消息转发 {post.attachments.length} 个附件</small>}
        {chosen.length>0&&<small>已选 {chosen.length} 位</small>}
      </div>
      {error&&<p className="form-error" role="alert">{error}</p>}
      <div className="chat-forward-actions">
        <button type="button" className="ui-button ui-button--ghost ui-button--compact" disabled={busy} onClick={onClose}>取消</button>
        <button type="button" className="ui-button ui-button--ghost ui-button--compact" disabled={!chosen.length||busy} onClick={composeWithNote}>写附言</button>
        <button type="button" className="ui-button ui-button--primary ui-button--compact" disabled={!chosen.length||busy} onClick={()=>void send()}>
          {busy?"转发中…":"直接转发"}
        </button>
      </div>
    </div>}
  />;
}
