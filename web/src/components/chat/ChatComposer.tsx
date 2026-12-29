import { stopCurrentVoice, voiceLayoutChanged } from "../../store/voiceActivity";
import {DraftAttachments} from "./DraftAttachments";
import {useChatDelivery} from "./useChatDelivery";
import { useEffect, useLayoutEffect, useRef, useState, type FormEvent, type KeyboardEvent } from "react";
import {bindReference} from "../../services/projectReference";
import {bindEditor} from "../../services/voiceEditor";
import { request } from "../../services/api";
import { confirmAction,toast } from "../../services/feedback";
import { canSendChat, type Topic } from "../../store/workbenchStore";
import { chatReads } from "../../services/navigation";
import { WorkspaceIcon } from "../layout/WorkspaceIcon";
import { type ChatTarget } from "./chatModel";
import { ChatMarkedText } from "./ChatMarkedText";
import { EmojiPicker, MemberPicker } from "./ComposerPicker";
import { applyInput, emptyDraft, mentionText, replaceText, type BeforeEdit, type ChatDraft, type Marker } from "./chatDraft";
import { skillMarks } from "./projectSkillQuery";
import { useProjectSkills } from "./ProjectSkillPicker";
import { useMobileViewport } from "../../services/mobileViewport";

import {useComposerCommands,type FollowupContext,type ReplyContext} from "./useComposerCommands";
import {composerTargets,mentionQuery} from "./composerTargets";
import {useComposerInput} from "./useComposerInput";
import type {Dispatch,Forward,Reedit} from "../../services/chatCommands";
export { emptyDraft, type ChatDraft } from "./chatDraft";
// A switch may unmount this composer. Keep references only as long as its exact draft lives.
const references=new WeakMap<ChatDraft,{reply:ReplyContext|null;followup:FollowupContext|null}>();
const limitBytes = 200 * 1024 * 1024;
const temporaryLimit = 1024 * 1024 * 1024;

export function ChatComposer({topic, targets, recentKeys=[], draft, update, storedDraft, sent, rendered, thread, archived, switching}:{
  topic:Topic; targets:ChatTarget[]; recentKeys?:string[]; draft:ChatDraft;
  rendered:boolean; thread:{current:HTMLDivElement|null};
  storedDraft:()=>ChatDraft|undefined;
  update:(d:ChatDraft,finish?:boolean)=>void; sent:()=>void; archived:boolean; switching:boolean
}) {
  const input = useRef<HTMLTextAreaElement>(null), picker = useRef<HTMLInputElement>(null);
  const highlight = useRef<HTMLDivElement>(null);
  const caret = useRef<number|null>(null);
  const [mode,setMode] = useState<Marker|"emoji"|null>(null);
  const [more,setMore]=useState(false);
  const [sheet,setSheet] = useState(false);
  const mobile=useMobileViewport();
  const [cursor,setCursor] = useState(0), [active,setActive] = useState(0);
  const [working,setBusy] = useState(false), [error,setError] = useState("");
  const [followup,setFollowup] = useState<FollowupContext|null>(()=>references.get(draft)?.followup??null);
  const [pendingForward,setPendingForward] = useState<Forward|null>(null);
  const [pendingDispatch,setPendingDispatch] = useState<Dispatch|null>(null);
  const [replyTarget,setReplyTarget]=useState<ReplyContext|null>(()=>references.get(draft)?.reply??null);
  useLayoutEffect(()=>{
    if(replyTarget||followup)references.set(draft,{reply:replyTarget,followup});
    else references.delete(draft);
  },[draft,replyTarget,followup]);
  const [needRecipient,setNeedRecipient] = useState(false);
  const [reedit,setReedit] = useState<Reedit|null>(null);
  const submitting = useRef(false);
  const busy=working||!!draft.delivery;
  const disabled = archived || switching;
  const {post,delayed,receipt}=useChatDelivery({topic:topic.id,draft,rendered,switching,thread,input,update,sent,onRendered(){
    setFollowup(null);setReplyTarget(null);setNeedRecipient(false);setReedit(null);setPendingForward(null);
    setMode(null);setSheet(false);setError("");input.current?.focus();
  }});
  const pickerMarker=mode==="@"||mode==="#"?mode:null;
  const match = mentionQuery(draft.text,cursor);
  const recipients = [...new Map(draft.mentions.filter(mention=>mention.marker==="@").map(({target})=>[target.key,target])).values()];
  const skills=useProjectSkills({topic,field:input,mobile,recipients:recipients.map(row=>row.key),
    disabled:disabled || busy || !!pendingForward || !!pendingDispatch,
    insert:(value,start,end)=>write(replaceText(draft,start,end,value),start+value.length),
    closeOthers:()=>{setMode(null);setSheet(false);},error:setError});
  const projectMarks=skillMarks(draft.text);
  const {human,search,matches,recentTargets}=composerTargets(targets,recipients,needRecipient?recentKeys:[],
    pickerMarker,match,pendingForward?.textOnly===false || pendingDispatch?.textOnly===false);

  const editor=useComposerInput({input,draft,mobile,storedDraft,change:changeText,
    begin(){stopVoice();skills.close();setMode(null);setSheet(false);},
    select(field){skills.selectionChanged(field);setCursor(field.selectionStart);},
    preserve(next){
      if(replyTarget||followup)references.set(next,{reply:replyTarget,followup});
      update(next);
    }
  });
  const {composing}=editor;
  useLayoutEffect(()=>{
    if (caret.current==null || !input.current) return;
    input.current.focus();
    input.current.setSelectionRange(caret.current,caret.current);
    caret.current=null;
  });

  function write(value:ChatDraft,position:number) {
    skills.close();
    caret.current=position;
    editor.reset();
    setCursor(position);setMode(null);setSheet(false);setError("");
    update(value);
  }

  const [preview,setPreview]=useState("");
  const [undo,remember]=useState<{before:ChatDraft;after:ChatDraft;pos:number}>();
  const undoable=undo && draft===undo.after && !busy && !disabled;
  function undoVoice(){
    if(!undoable)return;
    stopVoice();write(undo.before,undo.pos);remember(undefined);
  }
  const [voiceAddition,markVoice]=useState("");
  useEffect(()=>{
    if(!voiceAddition)return;
    const timer=setTimeout(()=>markVoice(""),850);
    return ()=>clearTimeout(timer);
  },[voiceAddition]);
  const paths=draft.projectPaths??[];
  useLayoutEffect(()=>bindReference({topic:topic.id,project:topic.project,insert(path){
    if(!canSendChat(topic.id)||busy||disabled||submitting.current||pendingDispatch||pendingForward||composing)return false;
    stopVoice();
    write({...draft,requestId:undefined,projectPaths:[...new Set([...paths,path])]},input.current?.selectionStart??draft.text.length);
    return true;
  }}));
  function stopVoice(){stopCurrentVoice.request();}
  useLayoutEffect(()=>{
    const field=input.current;
    if(!field)return;
    return bindEditor({topic:topic.id,field,draft,targets,preview:setPreview,highlight:markVoice,reply:replyTarget?.id,
      submit:opId=>send(undefined,false,true,opId),
      storedDraft,
      clearIf(expected){
        if(storedDraft()!==expected || expected.delivery)return false;
        update(emptyDraft());
        return true;
      },
      constrained:!!paths.length||!!replyTarget||!!followup,ready:!busy&&!disabled&&!pendingForward&&!pendingDispatch&&!composing,
      write:(next,pos)=>{
        remember({before:draft,after:next,pos:field.selectionStart});
        setNeedRecipient(false);write(next,pos);
      }});
  });
  useEffect(()=>{
    const field=input.current!;
    const stopOnChange=(e:Event)=>{
      if((e.target as Element).closest(".voice-command"))setMore(false);
      if(e.target!==field && !(e.target as Element).closest("#voice-tools-slot,#assistant-slot,#voice-surface,.chat-send"))stopVoice();
    };
    const onChange=(event:Event)=>{if(event.target!==field)stopVoice();};
    const form=field.form!;
    form.addEventListener("click",stopOnChange,true);
    form.addEventListener("change",onChange,true);
    return ()=>{
      form.removeEventListener("click",stopOnChange,true);
      form.removeEventListener("change",onChange,true);
    };
  },[]);

  function choose(choice:ChatTarget,marker:Marker,completeQuery=true) {
    const field=input.current;
    if (!field || disabled || busy) return;
    if (marker==="@" && (human || choice.kind==="human" && recipients.length)) return;
    const position=completeQuery?field.selectionStart:draft.text.length;
    const end=completeQuery?field.selectionEnd:position;
    const query=completeQuery?mentionQuery(draft.text,position):null;
    const start=query?.marker===marker?query.start:position;
    const prefix=!completeQuery && draft.text && !/\s$/.test(draft.text) ? " " : "";
    const mention={start:start+prefix.length,target:choice,marker};
    const value=prefix+mentionText(mention)+(/\s/.test(draft.text[end]??"")?"":" ");
    const next=replaceText(draft,start,end,value);
    if (next.text.length>field.maxLength) return;
    next.mentions.push(mention);
    if (mobile) field.focus({preventScroll:true});
    setNeedRecipient(false);
    write(next,start+value.length);
  }

  useComposerCommands({topic:topic.id,input,targets,recipients,draft,write,stopVoice,
    blocked:()=>busy||disabled||submitting.current||editor.editing(),
    openPicker(){
      setActive(0);setMode("@");setSheet(mobile);
      if(mobile)input.current?.blur();
      else input.current?.focus();
    },
    setError,setPendingDispatch,setPendingForward,setReplyTarget,setFollowup,setNeedRecipient,setReedit});
  useEffect(()=>{setPendingForward(null);setPendingDispatch(null);setNeedRecipient(false);setReedit(null);},[topic.id]);

  function changeText(field:HTMLTextAreaElement,previous:BeforeEdit|null) {
    if(!composing)stopVoice();
    const text=field.value, position=field.selectionStart;
    const next=applyInput(draft,text,position,previous);
    skills.change(field);
    update(next);setCursor(position);setActive(0);setSheet(false);
    const query=mentionQuery(text,position);
    setMode(query && !next.mentions.some(mention=>position>mention.start && position<=mention.start+mentionText(mention).length)?query.marker:null);
  }
  function openMembers(marker:Marker) {
    setActive(0);
    if (mode===marker && (!mobile || sheet)) {
      setMode(null);setSheet(false);
      return;
    }
    setMode(marker);setSheet(mobile);
    if (mobile) input.current?.blur();
    else input.current?.focus();
  }
  function addFiles(files:FileList | File[]) {
    if(disabled||busy)return;
    const combined = [...draft.files,...Array.from(files)];
    if (combined.length>20 || combined.reduce((size,file)=>size+file.size,0)>temporaryLimit) {
      setError("每条消息最多 20 个附件，临时传输总大小不超过 1 GiB。");return;
    }
    update({...draft,files:combined,requestId:undefined});setError("");
  }
  function put(value:string) {
    const start=input.current?.selectionStart??draft.text.length, end=input.current?.selectionEnd??start;
    write(replaceText(draft,start,end,value),start+value.length);
  }
  async function applyReedit() {
    if (!reedit || busy) return;
    const hasUnsent=Boolean(paths.length || draft.text.trim() || draft.files.length || (draft.reusedAttachments?.length ?? 0)>0);
    if (hasUnsent && !await confirmAction("当前输入框已有未发送的草稿，重新编辑将覆盖当前草稿。继续？",{confirmLabel:"覆盖并编辑"})) return;
    let next:ChatDraft={...emptyDraft(), reuseFrom:reedit.attachments.length ? reedit.postId : undefined, reusedAttachments:reedit.attachments.length ? [...reedit.attachments] : undefined};
    const validTargets=targets.filter(t=>reedit.recipientKeys.includes(t.key) && !t.referenceOnly);
    let bodyText=reedit.text;
    let pos=0;
    for (const target of validTargets) {
      const token="@"+target.name.slice(1);
      const idx=bodyText.indexOf(token);
      if (idx>=0) {
        next.mentions.push({marker:"@",target,start:idx});
      } else {
        const prefix=token+" ";
        next.mentions=next.mentions.map(m=>({...m,start:m.start+prefix.length}));
        next.mentions.push({marker:"@",target,start:0});
        bodyText=prefix+bodyText;
      }
    }
    next={...next,text:bodyText};
    pos=next.text.length;
    setReedit(null);
    setPendingForward(null);
    setPendingDispatch(null);
    setReplyTarget(null);
    setNeedRecipient(false);
    const expiredNames=reedit.attachments.filter(a=>a.expired).map(a=>a.name);
    write(next,pos);
    if (expiredNames.length) setError(`原附件已过期，请先点击「×」移除过期附件（${expiredNames.join("、")}），再重新选择或直接发送。`);
  }
  async function send(event?:FormEvent, allowGroupOnly=false, spoken=false,opId?:string) {
    event?.preventDefault();
    if (editor.editing() || busy || disabled || submitting.current || !canSendChat(topic.id)) return;
    skills.close();
    if (pendingDispatch) {
      stopVoice();
      if (!recipients.length) {
        setError("请先 @ 选择要补投的收件人。");
        setActive(0);setMode("@");setSheet(mobile);
        if (!mobile) input.current?.focus();
        return;
      }
      if (human && !pendingDispatch.textOnly) {
        setError("跨端用户仅支持纯文本消息（8000 字以内）。");
        return;
      }
      const requestId=draft.requestId??Array.from(crypto.getRandomValues(new Uint8Array(16)),b=>b.toString(16).padStart(2,"0")).join("");
      submitting.current=true;setBusy(true);setError("");
      try {
        if (!draft.requestId) update({...draft,requestId});
        await request("/topics/"+topic.id+"/chat/"+encodeURIComponent(pendingDispatch.postId)+"/dispatch",{method:"POST",body:{
          requestId,targets:recipients.filter(t=>t.kind!=="human").map(t=>t.key),humanPeer:human?.key
        }});
        update(emptyDraft());setPendingDispatch(null);setMode(null);setSheet(false);sent();input.current?.focus();
      } catch(e) {setError((e as Error).message);}
      finally {submitting.current=false;setBusy(false);}
      return;
    }
    if (pendingForward) {
      stopVoice();
      if (!recipients.length) {
        setError("请先 @ 选择要转发的收件人。");
        setActive(0);setMode("@");setSheet(mobile);
        if (!mobile) input.current?.focus();
        return;
      }
      if (human && !pendingForward.textOnly) {
        setError("跨端用户仅支持转发纯文本消息（8000 字以内）。");
        return;
      }
      const atMentions=[...draft.mentions].filter(m=>m.marker==="@").sort((a,b)=>b.start-a.start);
      let noteText=draft.text;
      for (const m of atMentions) {
        const len=mentionText(m).length;
        noteText=noteText.slice(0,m.start)+noteText.slice(m.start+len);
      }
      const note=noteText.trim()||undefined;
      const requestId=draft.requestId??Array.from(crypto.getRandomValues(new Uint8Array(16)),b=>b.toString(16).padStart(2,"0")).join("");
      submitting.current=true;setBusy(true);setError("");
      try {
        await post("/topics/"+topic.id+"/chat/"+encodeURIComponent(pendingForward.postId)+"/forward",{
          requestId,targets:recipients.filter(t=>t.kind!=="human").map(t=>t.key),humanPeer:human?.key,note
        },requestId);
      } catch(e) {setError((e as Error).message);}
      finally {submitting.current=false;setBusy(false);}
      return;
    }
    const reused=draft.reusedAttachments??[];
    if(spoken && paths.length)return;
    if (!paths.length && !draft.text.trim() && !draft.files.length && !reused.length) return;
    if(draft.voiceTarget){
      const to=draft.voiceTarget;
      if(recipients.length!==1 || recipients[0].key!==to.id || topic.id!==to.topicId){
        setError("语音草稿仅能发给已选成员，请重新选择收件人");return;
      }
      if(draft.text.trim()===mentionText(draft.mentions.find(m=>m.marker==="@")!) &&
        !draft.files.length&&!reused.length){setError("请继续口述或输入消息");input.current?.focus();return;}
    }
    if(!spoken)stopVoice();
    const expiredReused=reused.filter(a=>a.expired);
    if (expiredReused.length) {
      setError(`原附件已过期，请先点击「×」移除过期附件（${expiredReused.map(a=>a.name).join("、")}），再重新选择或直接发送。`);
      return;
    }
    if (pickerMarker==="@" && match?.marker==="@" && matches.length) {
      setError("请选择要 @ 的收件人。");input.current?.focus();return;
    }
    if (replyTarget?.questionTarget) {
      if (recipients.length!==1 || recipients[0].key!==replyTarget.questionTarget) {
        setError("自定义回复仅限原提问人，请保留该收件人或取消引用。");input.current?.focus();return;
      }
      const mention=draft.mentions.find(m=>m.marker==="@");
      if (!mention || draft.text.trim()===mentionText(mention)) {
        setError("请填写自定义回复内容。");input.current?.focus();return;
      }
    }
    if (!allowGroupOnly && !recipients.length) {
      setNeedRecipient(true);
      setActive(0);setMode("@");setSheet(mobile);
      if (!mobile) input.current?.focus();
      return;
    }
    if (human && (draft.files.length || reused.length)) {setError("跨端用户聊天支持文本。项目附件可在本群发送。");return;}
    const temporary=draft.files.reduce((size,file)=>size+file.size,0)>limitBytes;
    const requestId=draft.requestId??opId??Array.from(crypto.getRandomValues(new Uint8Array(16)),b=>b.toString(16).padStart(2,"0")).join("");
    const bodyText=[draft.text,...paths.map(path=>"项目文件："+path)].filter(Boolean).join("\n");
    const text=followup ? `【追加补充（原消息 ${followup.id.slice(0,8)}）：${followup.summary}】\n${bodyText}` : bodyText;
    const payload = {
      requestId,temporary,text,voiceTarget:draft.voiceTarget,
      targets:recipients.filter(t=>t.kind!=="human").map(t=>t.key),
      humanPeer:human?.key,
      ...(followup ? {replyTo:followup.id} : replyTarget ? {replyTo:replyTarget.id} : {}),
      ...(replyTarget?.questionTarget ? {answerChoice:true} : {}),
      ...(draft.reuseFrom && reused.length ? {reuseFrom:draft.reuseFrom, attachmentKeys:reused.map(a=>a.key)} : {})
    };
    let body:typeof payload | FormData = payload;
    if (draft.files.length) {
      const form = new FormData();
      form.append("message",JSON.stringify(payload));
      draft.files.forEach(file=>form.append("files",file,file.name));
      body=form;
    }
    submitting.current=true;setBusy(true);setError("");
    try {
      if (projectMarks.length) await skills.validate(draft.text);
      if (temporary && !await confirmAction("附件超过 200 MiB。使用临时传输，文件在上传完成后 24 小时有效。继续发送？", {confirmLabel:"发送"})) return;
      if (!input.current?.isConnected || !canSendChat(topic.id)) return;
      await post("/topics/"+topic.id+"/chat",body,requestId);
      if(spoken)toast("消息已入列","success");
      return true;
    } catch(e) {setError((e as Error).message);}
    finally {submitting.current=false;setBusy(false);}
  }
  function onKey(event:KeyboardEvent<HTMLTextAreaElement>) {
    if(busy)return;
    if (editor.editing() || event.nativeEvent.isComposing || event.keyCode===229) return;
    if(undoable && (event.ctrlKey||event.metaKey) && !event.shiftKey && event.key.toLowerCase()==="z"){
      event.preventDefault();undoVoice();return;
    }
    if (event.key==="Enter" && !canSendChat(topic.id)) {event.preventDefault();return;}
    if (event.key==="Enter" && event.shiftKey) return;
    if (skills.onKey(event)) return;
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
  useEffect(()=>{
    voiceLayoutChanged.publish();
    return voiceLayoutChanged.publish;
  },[topic.id]);

  const recipientButton=<button type="button" className="text-button chat-at" title="选择收件人" aria-label="选择收件人" disabled={disabled || busy}
          aria-expanded={pickerMarker==="@"}
          onClick={()=>openMembers("@")}>@</button>;
  const label=busy?"发送中…":pendingDispatch?"补投":pendingForward?"转发":"发送";
  return <form className="chat-composer" onSubmit={send} onDragOver={event=>event.preventDefault()} onDrop={event=>{
    event.preventDefault();if (!disabled && !busy) addFiles(event.dataTransfer.files);
  }}>
    {preview&&<div className="dictation-preview" role="status">{preview}</div>}
    <div className="chat-composer-body">
    {undoable&&<div className="chat-followup-bar"><span className={voiceAddition?"voice-added":undefined}>{voiceAddition||(draft.voiceTarget?"已填入草稿，检查后发送":"听写已插入")}</span>
      <button type="button" className="text-button" onClick={undoVoice}>撤销</button></div>}
    <DraftAttachments draft={draft} busy={busy} update={update} setError={setError} stopVoice={stopVoice}/>
    {reedit && <div className="chat-followup-bar chat-reedit-bar" role="status">
      <span>已撤回消息{(()=>{
        const expired=reedit.attachments.filter(a=>a.expired).length;
        const valid=reedit.attachments.length-expired;
        if (expired>0 && valid>0) return `（${valid} 个有效附件，${expired} 个附件已过期）`;
        if (expired>0) return `（${expired} 个附件已过期，重编后请先移除再重选或发送）`;
        if (valid>0) return `（含 ${valid} 个有效附件）`;
        return "";
      })()}</span>
      <div className="chat-bar-actions">
        <button type="button" className="button compact" disabled={busy} onClick={()=>void applyReedit()}>重新编辑</button>
        <button type="button" className="text-button" aria-label="关闭重新编辑提示" disabled={busy} onClick={()=>setReedit(null)}>×</button>
      </div>
    </div>}
    {needRecipient && !recipients.length && !pendingForward && !pendingDispatch && <div className="chat-followup-bar chat-recipient-guard" role="status">
      <div className="chat-guard-main">
        <span>请选择收件人：</span>
        {recentTargets.map(target=><button key={target.key} type="button" className="button compact" disabled={busy}
          onClick={()=>choose(target,"@",false)}>{target.name}</button>)}
      </div>
      <div className="chat-bar-actions">
        <button type="button" className="text-button" disabled={busy} onClick={()=>void send(undefined,true)}>仅发群聊</button>
        <button type="button" className="text-button" aria-label="关闭选人提示" disabled={busy} onClick={()=>setNeedRecipient(false)}>×</button>
      </div>
    </div>}
    {pendingDispatch && <div className="chat-followup-bar" role="status">
      <span title={`补选收件人：${pendingDispatch.summary}`}>补选收件人：{pendingDispatch.summary}</span>
      <button type="button" className="text-button" aria-label="取消补选收件人" disabled={busy} onClick={()=>{setPendingDispatch(null);setMode(null);setSheet(false);}}>×</button>
    </div>}
    {replyTarget && <div className="chat-followup-bar" role="status">
      <span title={`回复 ${replyTarget.sender}：${replyTarget.summary}`}>{replyTarget.questionTarget?"自定义回复":"回复"} {replyTarget.sender} #{replyTarget.id.slice(0,8)}：{replyTarget.summary}</span>
      <button type="button" className="text-button" aria-label="取消引用回复" disabled={busy} onClick={()=>setReplyTarget(null)}>×</button>
    </div>}
    {followup && <div className="chat-followup-bar" role="status">
      <span title={followup.summary}>追加至：{followup.summary}</span>
      <button type="button" className="text-button" aria-label="取消追加" disabled={busy} onClick={()=>setFollowup(null)}>×</button>
    </div>}
    {pendingForward && <div className="chat-followup-bar" role="status">
      <span title={`转发：${pendingForward.summary}`}>
        转发：{pendingForward.summary}{pendingForward.attachmentCount>0?`（附 ${pendingForward.attachmentCount} 个文件）`:""}
      </span>
      <button type="button" className="text-button" aria-label="取消转发" disabled={busy} onClick={()=>{setPendingForward(null);setMode(null);setSheet(false);}}>×</button>
    </div>}
    <div className="chat-compose-box">
      {mobile&&<button type="button" className="chat-more" aria-label="更多消息工具" aria-expanded={more}
        onClick={()=>{setMore(!more);setMode(null);}} onMouseDown={e=>e.preventDefault()}><WorkspaceIcon name="moreCircle"/></button>}
      <div className="chat-editor" data-highlight={(draft.mentions.length>0||projectMarks.length>0)&&!composing}>
        <div className="chat-editor-highlight" ref={highlight} aria-hidden="true">
          <ChatMarkedText text={draft.text} marks={[...projectMarks,...draft.mentions.map(mention=>({start:mention.start,text:mentionText(mention)}))]}/>
          {draft.text.endsWith("\n")&&"\u200b"}
        </div>
        <textarea id="group-chat-input" ref={input} rows={mobile?1:3} aria-label="群聊消息" disabled={disabled} readOnly={busy} aria-busy={busy}
        maxLength={120000} placeholder={switching?"正在切换小组":archived?"此小组已归档":pendingForward?(recipients.length?"输入转发附言（可留空直接转发）":"请 @ 选择转发对象，可附言或直接转发"):mobile?"输入消息":"@ 选收件人 · # 引用成员 · / 引用技能"} {...editor.props}
        aria-expanded={!!pickerMarker || skills.open} aria-controls={skills.open?skills.id:pickerMarker?"chat-recipients":undefined}
        onScroll={event=>{if(highlight.current)highlight.current.scrollTop=event.currentTarget.scrollTop;}}
          onPaste={event=>{if(event.clipboardData.files.length){event.preventDefault();addFiles(event.clipboardData.files);}}} onKeyDown={onKey}/>
        <div id="voice-surface" data-available={!composing&&!disabled&&!busy&&!pendingForward&&!pendingDispatch&&
          !draft.text&&!replyTarget&&!followup&&!draft.files.length&&!draft.reusedAttachments?.length}/>
      </div>
      {mobile&&recipientButton}
      {skills.panel}
      {pickerMarker && <MemberPicker key={pickerMarker+search} id="chat-recipients" marker={pickerMarker}
        choices={matches} active={active} setActive={setActive} choose={member=>choose(member,pickerMarker)}
        presentation={mobile ? sheet ? "sheet" : "keyboard" : "inline"} anchor={input}
        close={()=>{setMode(null);setSheet(false);}} hideKeyboard={()=>{input.current?.blur();setSheet(true);}}/>}
      {mode==="emoji" && <EmojiPicker choose={put}/>}
      <div className="chat-composer-tools" data-more={more} role="group" aria-label="消息工具">
        <div className="chat-extra-tools">
        <button type="button" className="text-button" title="表情" aria-label="表情" aria-expanded={mode==="emoji"} disabled={disabled || busy}
          onClick={()=>setMode(mode==="emoji"?null:"emoji")}><WorkspaceIcon name="smile"/></button>
        <button type="button" className="text-button" title="选择图片或文件" aria-label="选择图片或文件" disabled={disabled || busy || !!human || !!pendingForward}
          onClick={()=>picker.current?.click()}><WorkspaceIcon name="attachment"/></button>
        {!mobile&&recipientButton}
        <button type="button" className="text-button" title="引用用户或 Agent（只写入正文）" aria-label="引用成员" disabled={disabled || busy}
          aria-expanded={pickerMarker==="#"}
          onClick={()=>openMembers("#")}>#</button>
        {!pendingForward && !pendingDispatch && skills.button}
        <input ref={picker} type="file" multiple hidden onChange={e=>{if(e.target.files)addFiles(e.target.files);e.target.value="";}}/>
        <div id="voice-tools-slot" onClick={()=>setMode(null)}/>
        </div>
        <div className="voice-dock">
          <div id="assistant-slot"/>
        </div>
        {delayed&&receipt?<button type="button" className="button compact chat-send" disabled={disabled}
          onClick={()=>void chatReads.get(topic.id)?.refresh(true,true)}>重新同步</button>:<button type="submit" className="button compact chat-send" disabled={disabled || busy || (pendingForward||pendingDispatch ? !recipients.length : (!paths.length && !draft.text.trim() && !draft.files.length && !(draft.reusedAttachments?.length)))}
          aria-label={label} aria-busy={busy} title="回车发送 · Shift+回车换行">{mobile?(busy?<span className="chat-send-spinner" aria-hidden="true"/>:label==="发送"?<WorkspaceIcon name="sendUp"/>:label):label}</button>}
      </div>
    </div>
    </div>
    {error && <p className="form-error" role="alert">{error}</p>}
  </form>;
}
