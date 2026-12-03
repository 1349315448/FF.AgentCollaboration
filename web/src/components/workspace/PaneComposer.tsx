import { useEffect, useLayoutEffect, useRef, useState } from "react";
import { request } from "../../services/api";
import { useWorkbench } from "../../store/workbenchStore";
import { chatTargets, groupLinks, type ChatTarget } from "../chat/chatModel";
import { EmojiPicker, MemberPicker } from "../chat/ComposerPicker";
import { WorkspaceIcon } from "../layout/WorkspaceIcon";
import { usePane } from "./panePresentation";

interface Attachment { file:File; preview?:string }
const fileLimit = 20 * 1024 * 1024;

export function PaneComposer() {
  const pane = usePane();
  const {snapshot} = useWorkbench();
  const [text,setText] = useState("");
  const [caret,setCaret] = useState(0);
  const [choice,setChoice] = useState(0);
  const [dismissed,setDismissed] = useState(false);
  const [emojiOpen,setEmojiOpen] = useState(false);
  const [attachments,setAttachments] = useState<Attachment[]>([]);
  const [preview,setPreview] = useState<Attachment>();
  const [error,setError] = useState("");
  const [sending,setSending] = useState(false);
  const pending = useRef(false);
  const requestId = useRef("");
  const urls = useRef(new Set<string>());
  const editor = useRef<HTMLTextAreaElement>(null);
  const picker = useRef<HTMLInputElement>(null);
  const dialog = useRef<HTMLDialogElement>(null);
  useEffect(() => { const active=urls.current; return () => active.forEach(url=>URL.revokeObjectURL(url)); },[]);
  useEffect(() => { if (preview) dialog.current?.showModal(); },[preview]);
  const view = snapshot?.windows.find(item=>item.agent.id===pane?.id);
  const agent = view?.agent;
  const topic = snapshot?.topics.find(item=>item.id===agent?.topicId);
  const token = !dismissed && !emojiOpen && /(?:^|\s)#([^#\s]*)$/u.exec(text.slice(0,caret));
  const suggestions = topic && token ? chatTargets(snapshot,topic,groupLinks(snapshot,topic))
    .filter(item=>item.kind==="agent" && [item.name,item.engine,item.project,item.detail,item.groupName].join(" ").toLocaleLowerCase().includes(token[1].toLocaleLowerCase())) : [];

  function fitEditor() {
    const field=editor.current;
    if (!field || !field.clientWidth) return;
    field.style.height="auto";
    field.style.height=field.scrollHeight+"px";
  }
  useLayoutEffect(fitEditor,[text]);
  useLayoutEffect(()=>{
    const field=editor.current;
    if (!field) return;
    let width=-1;
    const resize=new ResizeObserver(([entry])=>{
      if (entry.contentRect.width!==width) {width=entry.contentRect.width;fitEditor();}
    });
    resize.observe(field.parentElement!);
    return ()=>resize.disconnect();
  },[pane?.id,agent?.dedicatedReadOnly]);

  function changed() {
    requestId.current="";
    setError(""); setChoice(0); setDismissed(false); setEmojiOpen(false);
  }
  function add(files:File[]) {
    if (pending.current || files.length===0) return;
    const oversized=files.find(file=>file.size>fileLimit);
    if (oversized) { setError(oversized.name+" 超过 20 MiB，请选择较小的文件"); return; }
    if (attachments.length+files.length>20) { setError("每条消息最多添加 20 个附件"); return; }
    changed();
    setAttachments([...attachments,...files.map(file=>{
      if (!file.type.startsWith("image/")) return {file};
      const preview=URL.createObjectURL(file);
      urls.current.add(preview);
      return {file,preview};
    })]);
  }
  function release(item:Attachment) {
    if (item.preview) { URL.revokeObjectURL(item.preview); urls.current.delete(item.preview); }
  }
  function insert(value:string,start:number,end:number) {
    changed();
    setText(text.slice(0,start)+value+text.slice(end));
    const position=start+value.length;
    setCaret(position);
    requestAnimationFrame(()=>{ editor.current?.focus(); editor.current?.setSelectionRange(position,position); });
  }
  function select(member:ChatTarget) {
    if (token) insert("#"+member.name.slice(1)+" ",caret-token[1].length-1,caret);
  }
  async function send() {
    if (!pane?.online || pending.current || (!text.trim() && !attachments.length)) return;
    pending.current=true; setSending(true); setError(""); setDismissed(true); setEmojiOpen(false);
    try {
      if (!requestId.current) requestId.current=Array.from(crypto.getRandomValues(new Uint8Array(16)),b=>b.toString(16).padStart(2,"0")).join("");
      const form=new FormData();
      form.append("id",requestId.current); form.append("text",text);
      attachments.forEach(({file})=>form.append("files",file,file.name));
      await request("/windows/"+pane.id+"/messages",{method:"POST",body:form});
      attachments.forEach(release); setAttachments([]); setText(""); setCaret(0); requestId.current="";
    } catch (e) { setError(e instanceof Error?e.message:"发送失败，草稿已保留"); }
    finally { pending.current=false; setSending(false); }
  }
  if (!pane || agent?.dedicatedReadOnly) return null;
  return <>{!!view?.inbox.length && <ul className="pane-send-queue" aria-label="当前终端的待发消息">
    {view.inbox.map(message=>{
      const body = message.text.trim() || (message.files[0] ?? message.document)?.split(/[\\/]/).pop() || "附件";
      const label = message.state==="delivery_uncertain" ? (message.nativeOffer==="cli-queued" ? "CLI 已入队，待接收" : message.nativeOffer==="pty-pointer" ? "待领取正文" : "待核对")
        : message.state==="writing" ? "发送中" : message.nativeOffer ? "待领取" : "待发送";
      return <li key={message.id} title={body}><WorkspaceIcon name="mailOutgoing"/><span>{body}</span><small>{label}</small></li>;
    })}
  </ul>}<form className="chat-composer pane-composer" aria-label={pane.name+" 的 CLI 输入框"}
    onSubmit={e=>{e.preventDefault(); void send();}}
    onDragOver={e=>{if(e.dataTransfer.types.includes("Files")) e.preventDefault();}}
    onDrop={e=>{if(e.dataTransfer.files.length){e.preventDefault(); add(Array.from(e.dataTransfer.files));}}}>
    {attachments.length>0 && <div className="pane-attachments">{attachments.map((item,i)=><span key={i}>
      {item.preview && <button type="button" aria-label={"预览 "+item.file.name} onClick={()=>setPreview(item)}><img src={item.preview} alt="" /></button>}
      <span title={item.file.name}>{item.file.name}</span>
      <button type="button" disabled={sending} aria-label={"移除 "+item.file.name} onClick={()=>{changed(); release(item); setAttachments(attachments.filter(a=>a!==item));}}><WorkspaceIcon name="close"/></button>
    </span>)}</div>}
    <div className="chat-compose-box">
      <div className="chat-editor"><textarea rows={1} ref={editor} value={text} readOnly={sending} aria-label="发送给当前 CLI" placeholder={"发给 "+pane.name+" · # 引用成员"}
        aria-expanded={!!token} aria-controls={token?"pane-members-"+pane.id:undefined}
        onSelect={e=>setCaret(e.currentTarget.selectionStart)}
        onChange={e=>{changed(); setText(e.target.value); setCaret(e.target.selectionStart);}}
        onPaste={e=>{if(e.clipboardData.files.length){e.preventDefault(); add(Array.from(e.clipboardData.files));}}}
        onKeyDown={e=>{
          if(e.nativeEvent.isComposing || e.nativeEvent.keyCode===229) return;
          if(e.key==="Escape" && (emojiOpen || token)){e.preventDefault();setDismissed(true);setEmojiOpen(false);return;}
          if(suggestions.length){
            if(e.key==="ArrowDown" || e.key==="ArrowUp"){e.preventDefault(); setChoice((choice+(e.key==="ArrowDown"?1:-1)+suggestions.length)%suggestions.length); return;}
            if(e.key==="Tab" || (e.key==="Enter" && !e.shiftKey)){e.preventDefault(); select(suggestions[Math.min(choice,suggestions.length-1)]); return;}
          }
          if(e.key==="Enter" && !e.shiftKey){e.preventDefault(); void send();}
        }}/></div>
      {token && <MemberPicker key={token[1]} id={"pane-members-"+pane.id} marker="#" choices={suggestions} active={choice} setActive={setChoice} choose={select}/>}
      {emojiOpen && <EmojiPicker choose={emoji=>insert(emoji,editor.current?.selectionStart??caret,editor.current?.selectionEnd??caret)}/>}
      <div className="chat-composer-tools" role="group" aria-label="终端消息工具">
        <button className="text-button" type="button" disabled={sending} title="表情" aria-label="表情" aria-expanded={emojiOpen}
          onClick={()=>{setEmojiOpen(!emojiOpen);setDismissed(true);editor.current?.focus();}}><WorkspaceIcon name="smile"/></button>
        <button className="text-button" type="button" disabled={sending} title="添加文件或图片（每个最多 20 MiB）" aria-label="添加终端附件"
          onClick={()=>picker.current?.click()}><WorkspaceIcon name="attachment"/></button>
        <button className="text-button" type="button" disabled={sending} title="引用成员" aria-label="引用成员" aria-expanded={!!token}
          onClick={()=>{
            if(token){setDismissed(true);editor.current?.focus();return;}
            const start=editor.current?.selectionStart??caret;
            insert(start>0 && !/\s/.test(text[start-1])?" #":"#",start,editor.current?.selectionEnd??caret);
          }}>#</button>
        <input type="file" ref={picker} hidden multiple onChange={e=>{add(Array.from(e.target.files??[])); e.target.value="";}}/>
        <button type="submit" className="button compact chat-send" disabled={!pane.online||sending||(!text.trim()&&!attachments.length)}
          aria-label="发送给此终端" title="回车发送 · Shift+回车换行">{sending?"发送中…":"发送"}</button>
      </div>
    </div>
    {error && <small role="alert">{error}</small>}
    {preview && <dialog ref={dialog} className="pane-image-preview" onClose={()=>setPreview(undefined)}>
      <button type="button" onClick={()=>dialog.current?.close()} aria-label="关闭预览"><WorkspaceIcon name="close"/></button>
      <img src={preview.preview} alt={preview.file.name}/><span>{preview.file.name}</span>
    </dialog>}
  </form></>;
}
