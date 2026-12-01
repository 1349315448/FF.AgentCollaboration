import { useEffect, useLayoutEffect, useRef, useState, type FormEvent, type KeyboardEvent } from "react";
import { request } from "../../services/api";
import { confirmAction } from "../../services/feedback";
import { canSendChat, type Topic } from "../../store/workbenchStore";
import { navigation } from "../../services/navigation";
import { WorkspaceIcon } from "../layout/WorkspaceIcon";
import { type ChatTarget } from "./chatModel";
import { ChatMarkedText } from "./ChatMarkedText";
import { EmojiPicker, MemberPicker } from "./ComposerPicker";

type Marker = "@"|"#";
interface Mention { start:number; target:ChatTarget; marker:Marker }
const mentionText=(mention:Mention)=>mention.marker+mention.target.name.slice(1);
export interface ChatDraft { text:string; mentions:Mention[]; files:File[] }
export const emptyDraft = ():ChatDraft => ({text:"",mentions:[],files:[]});
const limitBytes = 200 * 1024 * 1024;
const temporaryLimit = 1024 * 1024 * 1024;

function mentionQuery(text:string,cursor:number) {
  const match=text.slice(0,cursor).match(/(?:^|[^A-Za-z0-9._+@#-])([@#])([^\s@#，。！？、；：]*)$/);
  return match&&{marker:match[1] as Marker,term:match[2],start:cursor-match[2].length-1};
}

function replaceText(draft:ChatDraft,start:number,end:number,value:string):ChatDraft {
  const shift=value.length-(end-start);
  const mentions=draft.mentions.flatMap(mention=>{
    if (mention.start+mentionText(mention).length<=start) return [mention];
    if (mention.start>=end) return [{...mention,start:mention.start+shift}];
    return [];
  });
  return {...draft,text:draft.text.slice(0,start)+value+draft.text.slice(end),mentions};
}

export function ChatComposer({topic, targets, draft, update, sent, archived, switching}:{
  topic:Topic; targets:ChatTarget[]; draft:ChatDraft;
  update:(d:ChatDraft)=>void; sent:()=>void; archived:boolean; switching:boolean
}) {
  const input = useRef<HTMLTextAreaElement>(null), picker = useRef<HTMLInputElement>(null);
  const highlight = useRef<HTMLDivElement>(null);
  const edit = useRef<{text:string; start:number} | null>(null);
  const compositionStart = useRef<number|null>(null);
  const caret = useRef<number|null>(null);
  const [mode,setMode] = useState<Marker|"emoji"|null>(null);
  const [composing,setComposing]=useState(false);
  const [cursor,setCursor] = useState(0), [active,setActive] = useState(0);
  const [busy,setBusy] = useState(false), [error,setError] = useState("");
  const submitting = useRef(false);
  const disabled = archived || switching;
  const pickerMarker=mode==="@"||mode==="#"?mode:null;
  const match = mentionQuery(draft.text,cursor);
  const recipients = [...new Map(draft.mentions.filter(mention=>mention.marker==="@").map(({target})=>[target.key,target])).values()];
  const human = recipients.find(choice=>choice.kind==="human");
  const search=match?.marker===pickerMarker?match.term.toLocaleLowerCase():"";
  const listed=new Set<string>();
  const matches = targets.filter(choice=>{
    if (pickerMarker!=="#" && (choice.referenceOnly || human || recipients.length&&choice.kind==="human" || listed.has(choice.key))) return false;
    if (![choice.name,choice.engine,choice.detail,choice.project,choice.groupName].join(" ").toLocaleLowerCase().includes(search)) return false;
    listed.add(choice.key);
    return true;
  });

  useEffect(()=>{
    const field=input.current!;
    // 保留输入发生前的光标位置，避免重复的 @ 名称在删除或粘贴时绑定到另一段文字。
    const remember=(event:Event)=>{
      const inputEvent=event as InputEvent;
      const composing=inputEvent.isComposing ||
        inputEvent.inputType==="insertCompositionText" || inputEvent.inputType==="insertFromComposition";
      edit.current={text:field.value,start:composing?compositionStart.current??field.selectionStart:field.selectionStart};
      if (!composing) compositionStart.current=null;
    };
    field.addEventListener("beforeinput",remember);
    return ()=>field.removeEventListener("beforeinput",remember);
  },[]);
  useLayoutEffect(()=>{
    if (caret.current==null || !input.current) return;
    input.current.focus();
    input.current.setSelectionRange(caret.current,caret.current);
    caret.current=null;
  });

  function write(value:ChatDraft,position:number) {
    caret.current=position;
    edit.current=null;
    setCursor(position);setMode(null);setError("");
    update(value);
  }

  function choose(choice:ChatTarget,marker:Marker,completeQuery=true) {
    const field=input.current;
    if (!field || disabled || busy) return;
    if (marker==="@" && (human || choice.kind==="human" && recipients.length)) return;
    const position=field.selectionStart;
    const query=completeQuery?mentionQuery(draft.text,position):null;
    const start=query?.marker===marker?query.start:position;
    const mention={start,target:choice,marker};
    const value=mentionText(mention)+(/\s/.test(draft.text[field.selectionEnd]??"")?"":" ");
    const next=replaceText(draft,start,field.selectionEnd,value);
    if (next.text.length>field.maxLength) return;
    next.mentions.push(mention);
    write(next,start+value.length);
  }

  useLayoutEffect(()=>{
    function address(event:Event) {
      const {topic:owner,keys}=(event as CustomEvent<{topic:string;keys:string[]}>).detail;
      if (owner!==topic.id || !canSendChat(owner)) return;
      const target=targets.find(item=>keys.includes(item.key)&&!item.referenceOnly);
      if (!target) return;
      event.preventDefault();
      navigation.showWorkspaceSurface("chat");
      if (busy) return;
      if (recipients.some(item=>item.key===target.key)) {input.current?.focus();return;}
      if (human || target.kind==="human"&&recipients.length) {setError("请先清除草稿中已选的收件人。");return;}
      choose(target,"@",false);
    }
    window.addEventListener("ff:chat-recipient",address);
    return ()=>window.removeEventListener("ff:chat-recipient",address);
  });

  function changeText(field:HTMLTextAreaElement) {
    const previous=edit.current;
    edit.current=null;
    const text=field.value, position=field.selectionStart;
    // 一次原生编辑保留选区两边的内容。无法定位时清掉收件绑定，草稿文字仍保留。
    const start=Math.min(previous?.start??0,position);
    const end=draft.text.length-(text.length-position);
    const next=previous?.text===draft.text && end>=start && end<=draft.text.length &&
      draft.text.slice(0,start)===text.slice(0,start) && draft.text.slice(end)===text.slice(position)
      ? replaceText(draft,start,end,text.slice(start,position))
      : {...draft,text,mentions:[]};
    update(next);setCursor(position);setActive(0);
    const query=mentionQuery(text,position);
    setMode(query && !next.mentions.some(mention=>position>mention.start && position<=mention.start+mentionText(mention).length)?query.marker:null);
  }
  function addFiles(files:FileList | File[]) {
    const combined = [...draft.files,...Array.from(files)];
    if (combined.length>20 || combined.reduce((size,file)=>size+file.size,0)>temporaryLimit) {
      setError("每条消息最多 20 个附件，临时传输总大小不超过 1 GiB。");return;
    }
    update({...draft,files:combined});setError("");
  }
  function put(value:string) {
    const start=input.current?.selectionStart??draft.text.length, end=input.current?.selectionEnd??start;
    write(replaceText(draft,start,end,value),start+value.length);
  }
  async function send(event?:FormEvent) {
    event?.preventDefault();
    if (disabled || submitting.current || !canSendChat(topic.id) || (!draft.text.trim() && !draft.files.length)) return;
    if (pickerMarker==="@" && match?.marker==="@" && matches.length) {
      setError("请选择要 @ 的收件人。");input.current?.focus();return;
    }
    if (human && draft.files.length) {setError("跨端用户聊天支持文本。项目附件可在本群发送。");return;}
    const temporary=draft.files.reduce((size,file)=>size+file.size,0)>limitBytes;
    const payload = {temporary,text:draft.text,targets:recipients.filter(t=>t.kind!=="human").map(t=>t.key),humanPeer:human?.key};
    let body:typeof payload | FormData = payload;
    if (draft.files.length) {
      const form = new FormData();
      form.append("message",JSON.stringify(payload));
      draft.files.forEach(file=>form.append("files",file,file.name));
      body=form;
    }
    submitting.current=true;setBusy(true);setError("");
    try {
      if (temporary && !await confirmAction("附件超过 200 MiB。使用临时传输，文件在上传完成后 24 小时有效。继续发送？", {confirmLabel:"发送"})) return;
      if (!input.current?.isConnected || !canSendChat(topic.id)) return;
      await request("/topics/"+topic.id+"/chat",{method:"POST",body});
      update(emptyDraft());setMode(null);sent();input.current?.focus();
    } catch(e) {setError((e as Error).message);}
    finally {submitting.current=false;setBusy(false);}
  }
  function onKey(event:KeyboardEvent<HTMLTextAreaElement>) {
    if (event.nativeEvent.isComposing || event.keyCode===229) return;
    if (event.key==="Enter" && !canSendChat(topic.id)) {event.preventDefault();return;}
    if (event.key==="Enter" && event.shiftKey) return;
    if (mode && event.key==="Escape") {event.preventDefault();setMode(null);return;}
    if (pickerMarker && matches.length && ["ArrowDown","ArrowUp","Enter","Tab"].includes(event.key)) {
      event.preventDefault();
      if (event.key==="Enter" || event.key==="Tab") choose(matches[active]??matches[0],pickerMarker);
      else {
        const next=(active+matches.length+(event.key==="ArrowDown"?1:-1))%matches.length;
        setActive(next);
      }
    } else if (event.key==="Enter") {
      event.preventDefault();
      if (!event.repeat) void send();
    }
  }
  return <form className="chat-composer" onSubmit={send} onDragOver={event=>event.preventDefault()} onDrop={event=>{
    event.preventDefault();if (!disabled && !busy) addFiles(event.dataTransfer.files);
  }}>
    {recipients.length>0 && <div className="chat-compose-destination" role="group" aria-label="发送目标">
      {recipients.map(recipient=><span key={recipient.key} className="chat-compose-recipient" data-peer={recipient.kind==="human"}
        title={recipient.detail || recipient.name}>{recipient.name}</span>)}
    </div>}
    {draft.files.length>0 && <div className="chat-chips" aria-label="待发送的附件">{draft.files.map((file,index)=>
      <button type="button" key={index} className="chat-chip" disabled={busy} title={"移除 "+file.name} onClick={()=>
        update({...draft,files:draft.files.filter((_,i)=>i!==index)})}><WorkspaceIcon name="docs"/>{file.name} <span aria-hidden="true">×</span></button>)}</div>}
    <div className="chat-compose-box">
      <div className="chat-editor" data-highlight={draft.mentions.length>0&&!composing}>
        <div className="chat-editor-highlight" ref={highlight} aria-hidden="true">
          <ChatMarkedText text={draft.text} marks={draft.mentions.map(mention=>({start:mention.start,text:mentionText(mention)}))}/>
          {draft.text.endsWith("\n")&&"\u200b"}
        </div>
        <textarea id="group-chat-input" ref={input} rows={3} aria-label="群聊消息" disabled={disabled || busy}
        maxLength={120000} placeholder={switching?"正在切换小组":archived?"此小组已归档":"@ 选收件人 · # 引用成员"} value={draft.text}
        aria-expanded={!!pickerMarker} aria-controls={pickerMarker?"chat-recipients":undefined}
        onCompositionStart={event=>{compositionStart.current=event.currentTarget.selectionStart;setComposing(true);}}
        onCompositionEnd={()=>setComposing(false)}
        onScroll={event=>{if(highlight.current)highlight.current.scrollTop=event.currentTarget.scrollTop;}}
        onChange={event=>changeText(event.currentTarget)} onSelect={event=>setCursor(event.currentTarget.selectionStart)}
          onPaste={event=>{if(event.clipboardData.files.length){event.preventDefault();addFiles(event.clipboardData.files);}}} onKeyDown={onKey}/>
      </div>
      {pickerMarker && <MemberPicker key={pickerMarker+search} id="chat-recipients" marker={pickerMarker}
        choices={matches} active={active} setActive={setActive} choose={member=>choose(member,pickerMarker)}/>}
      {mode==="emoji" && <EmojiPicker choose={put}/>}
      <div className="chat-composer-tools" role="group" aria-label="消息工具">
        <button type="button" className="text-button" title="表情" aria-label="表情" aria-expanded={mode==="emoji"} disabled={disabled || busy}
          onClick={()=>setMode(mode==="emoji"?null:"emoji")}><WorkspaceIcon name="smile"/></button>
        <button type="button" className="text-button" title="选择图片或文件" aria-label="选择图片或文件" disabled={disabled || busy || !!human}
          onClick={()=>picker.current?.click()}><WorkspaceIcon name="attachment"/></button>
        <button type="button" className="text-button" title="选择收件人" aria-label="选择收件人" disabled={disabled || busy}
          aria-expanded={pickerMarker==="@"}
          onClick={()=>{setActive(0);setMode(mode==="@"?null:"@");input.current?.focus();}}>@</button>
        <button type="button" className="text-button" title="引用用户或 Agent（只写入正文）" aria-label="引用成员" disabled={disabled || busy}
          aria-expanded={pickerMarker==="#"}
          onClick={()=>{setActive(0);setMode(mode==="#"?null:"#");input.current?.focus();}}>#</button>
        <input ref={picker} type="file" multiple hidden onChange={e=>{if(e.target.files)addFiles(e.target.files);e.target.value="";}}/>
        <button type="submit" className="button compact chat-send" disabled={disabled || busy || (!draft.text.trim() && !draft.files.length)}
          title="回车发送 · Shift+回车换行">{busy?"发送中…":"发送"}</button>
      </div>
    </div>
    {error && <p className="form-error" role="alert">{error}</p>}
  </form>;
}
