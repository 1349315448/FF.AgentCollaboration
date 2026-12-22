import { useEffect, useLayoutEffect, useRef, useState } from "react";
import { request } from "../../services/api";
import { useMobileViewport } from "../../services/mobileViewport";
import { approvedGroupRecipients } from "../../services/permanentGroups";
import { mentionShortcut, useWorkbench } from "../../store/workbenchStore";
import { ChatMarkedText, findChatTextMarks } from "../chat/ChatMarkedText";
import { chatTargets, groupLinks, type ChatTarget } from "../chat/chatModel";
import { useProjectSkills } from "../chat/ProjectSkillPicker";
import { EmojiPicker, MemberPicker } from "../chat/ComposerPicker";
import { WorkspaceIcon } from "../layout/WorkspaceIcon";
import { usePane, usePaneView } from "./panePresentation";
import { PlatformStatusBar } from "./PlatformStatusBar";
import { PlatformApprovalCard } from "./PlatformApprovalCard";
import { toast } from "../../services/feedback";
import { refresh } from "../../runtime/workbench.js";
import type { Message } from "../../store/workbenchStore";

interface Attachment { file:File; preview?:string }
const fileLimit = 20 * 1024 * 1024;
const attachmentImageTypes:Record<string,string>={png:"png",jpg:"jpeg",jpeg:"jpeg",gif:"gif",webp:"webp",avif:"avif",bmp:"bmp",svg:"svg+xml"};

function shortcutChord(event:KeyboardEvent) {
  if (event.metaKey || event.getModifierState("AltGraph") || !(event.ctrlKey || event.altKey)) return null;
  const letter = /^(?:Key([A-Z])|Digit([0-9]))$/.exec(event.code);
  if (!letter) return null;
  return [event.ctrlKey && "Ctrl", event.altKey && "Alt", event.shiftKey && "Shift", letter[1] || letter[2]].filter(Boolean).join("+");
}

export function PaneComposer() {
  const pane = usePane();
  const platformView=usePaneView();
  const {snapshot} = useWorkbench();
  const [text,setText] = useState("");
  const [caret,setCaret] = useState(0);
  const [choice,setChoice] = useState(0);
  const [dismissed,setDismissed] = useState(false);
  const [memberSheet,setMemberSheet] = useState(false);
  const mobile=useMobileViewport();
  const [emojiOpen,setEmojiOpen] = useState(false);
  const [composing,setComposing] = useState(false);
  const [insertedMentions,setInsertedMentions] = useState<string[]>([]);
  const [attachments,setAttachments] = useState<Attachment[]>([]);
  const [preview,setPreview] = useState<Attachment>();
  const [error,setError] = useState("");
  const queuePending=useRef(false);
  const [queueAction,setQueueAction]=useState("");
  const [sending,setSending] = useState(false);
  const pending = useRef(false);
  const requestId = useRef("");
  const urls = useRef(new Set<string>());
  const selection = useRef({start:0,end:0});
  const textRef = useRef("");
  textRef.current = text;
  const editor = useRef<HTMLTextAreaElement>(null);
  const highlight = useRef<HTMLDivElement>(null);
  const picker = useRef<HTMLInputElement>(null);
  const dialog = useRef<HTMLDialogElement>(null);
  useEffect(() => { const active=urls.current; return () => active.forEach(url=>URL.revokeObjectURL(url)); },[]);
  useEffect(() => { if (preview) dialog.current?.showModal(); },[preview]);
  const view = snapshot?.windows.find(item=>item.agent.id===pane?.id);
  const agent = view?.agent;
  const topic = snapshot?.topics.find(item=>item.id===agent?.topicId);
  const skills=useProjectSkills({topic,field:editor,mobile,recipients:pane?[pane.id]:[],
    disabled:!platformView || sending || !!agent?.dedicatedReadOnly,insert,error:setError,
    closeOthers:()=>{setEmojiOpen(false);closeMembers();}});
  const token = !dismissed && !emojiOpen && /(?:^|\s)#([^#\s]*)$/u.exec(text.slice(0,caret));
  const memberOpen=!!token || mobile && memberSheet;
  const suggestions = topic && memberOpen ? chatTargets(snapshot,topic,groupLinks(snapshot,topic))
    .filter(item=>item.kind==="agent" && [item.name,item.engine,item.project,item.detail,item.groupName].join(" ").toLocaleLowerCase().includes((token ? token[1] : "").toLocaleLowerCase())) : [];

  const topicNames = new Map((snapshot?.topics ?? []).map(item=>[item.id,item.name]));
  const addresses = new Set<string>(["@全部", ...insertedMentions]);
  const references = new Set<string>();
  for (const item of snapshot?.windows ?? []) {
    addresses.add("@"+item.agent.name);
    references.add("#"+item.agent.name);
    const owner = topicNames.get(item.agent.topicId);
    if (owner) {
      addresses.add("@"+owner+"/"+item.agent.name);
      references.add("#"+owner+"/"+item.agent.name);
    }
  }
  for (const remote of snapshot?.federation?.remotes ?? []) {
    addresses.add("@"+remote.id);
    addresses.add("@"+remote.agentName);
    references.add("#"+remote.agentName);
  }
  for (const contact of snapshot?.federation?.contacts ?? []) {
    addresses.add("@"+contact.id);
    addresses.add("@"+contact.name);
    references.add("#"+contact.name);
  }
  if (agent) {
    for (const member of approvedGroupRecipients(snapshot?.federation?.groups,agent.topicId,agent.id)) {
      addresses.add("@"+member.key);
      addresses.add("@"+member.name);
      references.add("#"+member.name);
    }
  }
  const marks = text ? findChatTextMarks(text,[...addresses],[...references]).filter(mark=>!mark.href) : [];

  function fitEditor() {
    const field=editor.current;
    if (!field || !field.clientWidth) return;
    field.style.height="auto";
    field.style.height=field.scrollHeight+"px";
    if (highlight.current) {
      highlight.current.style.width=field.clientWidth+"px";
      highlight.current.scrollTop=field.scrollTop;
    }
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
  useEffect(()=>{
    const root=editor.current?.closest(".pane");
    if (!root) return;
    const onInsert=(event:Event)=>{
      const detail=(event as CustomEvent<{text?:string;kind?:"mention"|"text"}>).detail;
      const raw=detail?.text??"";
      if (!raw || pending.current) return;
      const current=textRef.current;
      const field=editor.current;
      const rawStart=field ? selection.current.start : current.length;
      const rawEnd=field ? selection.current.end : current.length;
      const start=Math.max(0,Math.min(rawStart,current.length));
      const end=Math.max(start,Math.min(rawEnd,current.length));
      const prefix=start>0 && !/\s/.test(current[start-1]) ? " " : "";
      const suffix=detail?.kind==="mention" && !/\s/.test(current[end]??"") ? " " : "";
      const value=prefix+raw+suffix;
      if (detail?.kind==="mention" && raw.startsWith("@")) {
        setInsertedMentions(items=>items.includes(raw)?items:[...items,raw]);
      }
      changed();
      const next=current.slice(0,start)+value+current.slice(end);
      textRef.current=next;
      setText(next);
      const position=start+value.length;
      selection.current={start:position,end:position};
      setCaret(position);
      requestAnimationFrame(()=>{
        editor.current?.focus();
        editor.current?.setSelectionRange(position,position);
      });
    };
    root.addEventListener("ff:pane-insert",onInsert);
    return ()=>root.removeEventListener("ff:pane-insert",onInsert);
  },[pane?.id,agent?.dedicatedReadOnly]);

  function changed() {
    skills.close();
    requestId.current="";
    setError(""); setChoice(0); setDismissed(false); setEmojiOpen(false); setMemberSheet(false);
  }
  function makeAttachment(file:File):Attachment {
    if (!file.type.startsWith("image/")) return {file};
    const preview=URL.createObjectURL(file);
    urls.current.add(preview);
    return {file,preview};
  }
  function add(files:File[]) {
    if (pending.current || queuePending.current || files.length===0) return;
    const oversized=files.find(file=>file.size>fileLimit);
    if (oversized) { setError(oversized.name+" 超过 20 MiB，请选择较小的文件"); return; }
    if (attachments.length+files.length>20) { setError("每条消息最多添加 20 个附件"); return; }
    changed();
    setAttachments(items=>[...items,...files.map(makeAttachment)]);
  }
  function release(item:Attachment) {
    if (item.preview) { URL.revokeObjectURL(item.preview); urls.current.delete(item.preview); }
  }
  function insert(value:string,start:number,end:number) {
    changed();
    const next=text.slice(0,start)+value+text.slice(end);
    setText(next);
    const position=start+value.length;
    selection.current={start:position,end:position};
    setCaret(position);
    requestAnimationFrame(()=>{ editor.current?.focus(); editor.current?.setSelectionRange(position,position); });
  }
  function select(member:ChatTarget) {
    const start=token ? caret-token[1].length-1 : selection.current.start;
    const end=token ? caret : selection.current.end;
    const prefix=!token && start>0 && !/\s/.test(text[start-1]) ? " " : "";
    if (mobile) editor.current?.focus({preventScroll:true});
    insert(prefix+"#"+member.name.slice(1)+" ",start,end);
    setDismissed(true);
  }
  function closeMembers() {setDismissed(true);setMemberSheet(false);}
  async function send() {
    if (!pane?.online || pending.current || queuePending.current || (!text.trim() && !attachments.length)) return;
    pending.current=true; setSending(true); setError(""); setDismissed(true); setEmojiOpen(false); setMemberSheet(false);
    try {
      skills.close();
      const command=text.trim();
      if (text.includes("【项目技能：")) await skills.validate(text);
      if (platformView?.conversation && !attachments.length && /^\/(?:model|effort|approval|reconnect)(?: |$)/i.test(command)) {
        await request(`/windows/${pane.id}/platform-control`,{method:"POST",
          body:{terminal:pane.platform?.terminal,action:"command",value:command}});
        if (/^\/(?:model|effort)$/i.test(command)) platformView.showTerminal();
        setText(""); setInsertedMentions([]); setCaret(0); selection.current={start:0,end:0}; requestId.current="";
        return;
      }
      if (!editor.current?.isConnected) return;
      if (!requestId.current) requestId.current=Array.from(crypto.getRandomValues(new Uint8Array(16)),b=>b.toString(16).padStart(2,"0")).join("");
      const form=new FormData();
      form.append("id",requestId.current); form.append("text",text);
      attachments.forEach(({file})=>form.append("files",file,file.name));
      await request("/windows/"+pane.id+"/messages",{method:"POST",body:form});
      attachments.forEach(release); setAttachments([]); setText(""); setInsertedMentions([]); setCaret(0); selection.current={start:0,end:0}; requestId.current="";
    } catch (e) { setError(e instanceof Error?e.message:"发送失败，草稿已保留"); }
    finally { pending.current=false; setSending(false); }
  }
  if (!pane || agent?.dedicatedReadOnly) return null;
  const queued = view?.inbox.filter(message=>!(pane.platform && message.state==="writing" && message.nativeOffer==="claimed")) ?? [];
  const queueRank=(message:Message)=>message.state!=="pending" ? 3
    : message.nativeOffer==="priority" ? 0 : message.source==="workbench-pane-user" ? 1 : 2;
  queued.sort((first,second)=>queueRank(first)-queueRank(second));
  const approval=pane.platform?.status?.pendingApproval;
  const mayBatch=view?.canMergeBatch===true;
  const canSendBatch=mayBatch&&pane.online&&!approval&&(view?.activity==="idle"||pane.platform?.status?.canSteer===true);
  async function sendBatch() {
    if (queuePending.current||pending.current||!pane) return;
    queuePending.current=true;
    setQueueAction("batch");
    try {await request(`/windows/${pane.id}/inbox/batch`,{method:"POST"});}
    catch (err) {toast(err instanceof Error?err.message:"合并发送失败","error");}
    finally {queuePending.current=false;setQueueAction("");void refresh();}
  }
  async function adjustQueue(message:Message,action:"edit"|"withdraw"|"interrupt-send"|"retry") {
    if (queuePending.current || pending.current || !pane) return;
    queuePending.current=true;
    setQueueAction(message.id+action);
    const route=`/windows/${pane.id}/messages/${message.id}`;
    try {
      if (action==="interrupt-send") {
        await request(`/windows/${pane.id}/platform-control`,{method:"POST",body:{action,terminal:pane.platform?.terminal,id:message.id}});
      } else if (action==="retry") {
        await request(`/windows/${pane.id}/inbox/${message.id}/retry`,{method:"POST"});
        toast("已重新排队");
      } else if (action==="edit") {
        if (attachments.length+message.files.length>20) throw new Error("请先移除部分草稿附件，再撤回编辑");
        const files=await Promise.all(message.files.map(async (path,index)=>{
          const response=await fetch(`/api${route}/files/${index}`);
          if (!response.ok) throw new Error("待发附件读取失败，消息未撤回");
          const name=(path.split(/[\\/]/).pop()??"附件").replace(/^\d{2}-/,"");
          const kind=attachmentImageTypes[name.split(".").at(-1)?.toLowerCase()??""];
          return new File([await response.blob()],name,{type:kind?`image/${kind}`:"application/octet-stream"});
        }));
        const draft=await request<{text:string}>(route+"?edit=true",{method:"DELETE"});
        changed();
        const restored=files.length && draft.text==="请查看附件" ? "" : draft.text;
        setText(current=>[current,restored].filter(Boolean).join("\n"));
        setAttachments(items=>[...items,...files.map(makeAttachment)]);
        requestAnimationFrame(()=>{
          const field=editor.current;
          if (!field) return;
          field.focus();
          field.setSelectionRange(field.value.length,field.value.length);
          selection.current={start:field.value.length,end:field.value.length};
          setCaret(field.value.length);
        });
      } else {
        await request(route,{method:"DELETE"});
        toast("已撤回");
      }
    } catch (err) { toast(err instanceof Error?err.message:"消息操作失败","error"); }
    finally {
      queuePending.current=false;
      setQueueAction("");
      void refresh();
    }
  }
  const busy=view?.activity==="working" || view?.activity==="waiting";
  const cliQueueLabel=busy?"已入 CLI 队列（工作中，空闲后执行）":"已入 CLI 队列，待执行";
  let order=0;
  return <>{queued.length > 0 && <ul className="pane-send-queue" aria-label="当前终端的待发消息">
    {mayBatch && <li className="pane-batch-row">
      <small>{agent?.autoBatch!==false?"可合并的消息将自动打包，每批最多 10 条":"自动合并已关闭"}</small>
      {canSendBatch&&<button className="text-button" type="button" disabled={!!queueAction||sending}
        onClick={()=>void sendBatch()}>{queueAction==="batch"?"正在安排…":"立即合并发送"}</button>}
    </li>}
    {queued.map(message=>{
      const body = message.text.trim() || (message.files[0] ?? message.document)?.split(/[\\/]/).pop() || "附件";
      const ahead=message.state==="pending" ? order++ : 0;
      const label = message.stalledReason ? "滞留待重推" : message.retryCount ? `自动重试中（${message.retryCount}/3）`
        : message.state==="delivery_uncertain" ? (message.nativeOffer==="cli-queued" ? cliQueueLabel : message.nativeOffer==="pty-pointer" ? "待领取正文" : "待核对")
        : message.state==="writing" ? "发送中" : message.nativeOffer==="priority" ? "正在打断 · 立即发送"
        : ahead ? `排队中（前有 ${ahead} 条）` : view?.deliveryWait ?? "排队中";
      const own=message.source==="workbench-pane-user", canWithdraw=!!message.stalledReason || message.state==="pending" && (own || pane.platform);
      return <li key={message.id} title={body} data-stalled={!!message.stalledReason}><WorkspaceIcon name="mailOutgoing"/><span>{body}</span><small>{label}</small>
        {!own && <small title={message.from}>@{message.from}</small>}
        {canWithdraw && <div className="platform-controls">
          {message.stalledReason && <button type="button" className="text-button" disabled={!!queueAction || sending || !pane.online}
            title={message.stalledReason==="receipt-unconfirmed" ? "请核对原会话是否已收到，再重推" : undefined}
            onClick={()=>void adjustQueue(message,"retry")}>{queueAction===message.id+"retry"?"重推中…":"重推"}</button>}
          {message.state==="pending" && pane.platform && busy && message.nativeOffer!=="priority" && <button type="button" className="text-button" disabled={!!queueAction || sending}
            onClick={()=>void adjustQueue(message,"interrupt-send")}>{queueAction===message.id+"interrupt-send"?"正在中断…":"打断并立即发"}</button>}
          {own && message.state==="pending" && <button type="button" className="text-button" disabled={!!queueAction || sending}
            onClick={()=>void adjustQueue(message,"edit")}>{queueAction===message.id+"edit"?"正在撤回…":"撤回编辑"}</button>}
          <button type="button" className="text-button" disabled={!!queueAction || sending}
            onClick={()=>void adjustQueue(message,"withdraw")}>{queueAction===message.id+"withdraw"?"撤回中…":"撤回"}</button>
        </div>}
      </li>;
    })}
  </ul>}{approval && <PlatformApprovalCard key={approval.id} windowId={pane.id} terminal={pane.platform?.terminal} approval={approval}/>}
  <PlatformStatusBar /><form className="chat-composer pane-composer" aria-label={pane.name+" 的 CLI 输入框"}
    onSubmit={e=>{e.preventDefault(); void send();}}
    onDragOver={e=>{if(e.dataTransfer.types.includes("Files")) e.preventDefault();}}
    onDrop={e=>{if(e.dataTransfer.files.length){e.preventDefault(); add(Array.from(e.dataTransfer.files));}}}>
    {attachments.length>0 && <div className="pane-attachments">{attachments.map((item,i)=><span key={i}>
      {item.preview && <button type="button" aria-label={"预览 "+item.file.name} onClick={()=>setPreview(item)}><img src={item.preview} alt="" /></button>}
      <span title={item.file.name}>{item.file.name}</span>
      <button type="button" disabled={sending} aria-label={"移除 "+item.file.name} onClick={()=>{changed(); release(item); setAttachments(attachments.filter(a=>a!==item));}}><WorkspaceIcon name="close"/></button>
    </span>)}</div>}
    <div className="chat-compose-box">
      <div className="chat-editor" data-highlight={marks.length>0 && !composing}>
        <div className="chat-editor-highlight" ref={highlight} aria-hidden="true">
          <ChatMarkedText text={text} marks={marks}/>
          {text.endsWith("\n")&&"\u200b"}
        </div>
        <textarea rows={1} ref={editor} value={text} readOnly={sending} aria-label="发送给当前 CLI" placeholder={"发给 "+pane.name+" · # 引用成员"+(platformView?" · / 引用技能":"")}
        aria-expanded={memberOpen || skills.open} aria-controls={skills.open?skills.id:memberOpen?"pane-members-"+pane.id:undefined}
        onCompositionStart={()=>setComposing(true)}
        onCompositionEnd={()=>setComposing(false)}
        onScroll={e=>{if(highlight.current)highlight.current.scrollTop=e.currentTarget.scrollTop;}}
        onSelect={e=>{skills.selectionChanged(e.currentTarget);selection.current={start:e.currentTarget.selectionStart,end:e.currentTarget.selectionEnd}; setCaret(e.currentTarget.selectionStart);}}
        onChange={e=>{changed(); if (platformView) skills.change(e.currentTarget); setText(e.target.value); selection.current={start:e.target.selectionStart,end:e.target.selectionEnd}; setCaret(e.target.selectionStart);}}
        onPaste={e=>{if(e.clipboardData.files.length){e.preventDefault(); add(Array.from(e.clipboardData.files));}}}
        onKeyDown={e=>{
          if(e.nativeEvent.isComposing || e.nativeEvent.keyCode===229) return;
          if(skills.onKey(e)) return;
          const chord=shortcutChord(e.nativeEvent);
          if(chord===mentionShortcut){
            e.preventDefault();
            const start=e.currentTarget.selectionStart??caret;
            insert(start>0 && !/\s/.test(text[start-1])?" #":"#",start,e.currentTarget.selectionEnd??caret);
            return;
          }
          if(chord==="Alt+Shift+F"){
            e.preventDefault();
            e.currentTarget.closest(".pane")?.dispatchEvent(new Event("ff:pane-open-files"));
            return;
          }
          if(e.key==="Escape" && (emojiOpen || memberOpen)){e.preventDefault();closeMembers();setEmojiOpen(false);return;}
          if(suggestions.length){
            if(e.key==="ArrowDown" || e.key==="ArrowUp"){e.preventDefault(); setChoice((choice+(e.key==="ArrowDown"?1:-1)+suggestions.length)%suggestions.length); return;}
            if(e.key==="Tab" || (e.key==="Enter" && !e.shiftKey)){e.preventDefault(); select(suggestions[Math.min(choice,suggestions.length-1)]); return;}
          }
          if(e.key==="Enter" && !e.shiftKey){e.preventDefault(); if (!e.repeat) void send();}
        }}/></div>
      {skills.panel}
      {memberOpen && <MemberPicker key={token ? token[1] : ""} id={"pane-members-"+pane.id} marker="#" choices={suggestions}
        active={choice} setActive={setChoice} choose={select} presentation={mobile ? memberSheet ? "sheet" : "keyboard" : "inline"}
        anchor={editor} close={closeMembers} hideKeyboard={()=>{editor.current?.blur();setMemberSheet(true);}}/>}
      {emojiOpen && <EmojiPicker choose={emoji=>insert(emoji,editor.current?.selectionStart??caret,editor.current?.selectionEnd??caret)}/>}
      <div className="chat-composer-tools" role="group" aria-label="终端消息工具">
        <button className="text-button" type="button" disabled={sending} title="表情" aria-label="表情" aria-expanded={emojiOpen}
          onClick={()=>{setEmojiOpen(!emojiOpen);closeMembers();editor.current?.focus();}}><WorkspaceIcon name="smile"/></button>
        <button className="text-button" type="button" disabled={sending} title="添加文件或图片（每个最多 20 MiB）" aria-label="添加终端附件"
          onClick={()=>picker.current?.click()}><WorkspaceIcon name="attachment"/></button>
        <button className="text-button" type="button" disabled={sending} title="引用成员" aria-label="引用成员" aria-expanded={memberOpen}
          onClick={()=>{
            if(mobile){editor.current?.blur();setEmojiOpen(false);setChoice(0);setMemberSheet(true);return;}
            if(token){setDismissed(true);editor.current?.focus();return;}
            const start=editor.current?.selectionStart??caret;
            insert(start>0 && !/\s/.test(text[start-1])?" #":"#",start,editor.current?.selectionEnd??caret);
          }}>#</button>
        {platformView && skills.button}
        <input type="file" ref={picker} hidden multiple onChange={e=>{add(Array.from(e.target.files??[])); e.target.value="";}}/>
        <button type="submit" className="button compact chat-send" disabled={!pane.online||sending||!!queueAction||(!text.trim()&&!attachments.length)}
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
