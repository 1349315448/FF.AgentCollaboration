import { useEffect, useLayoutEffect, useRef, useState, type FormEvent, type KeyboardEvent } from "react";
import {bindReference} from "../../services/projectReference";
import {bindEditor} from "../../services/voiceEditor";
import { request } from "../../services/api";
import { confirmAction,toast } from "../../services/feedback";
import { canSendChat, type Topic } from "../../store/workbenchStore";
import { chatReads, navigation } from "../../services/navigation";
import { WorkspaceIcon } from "../layout/WorkspaceIcon";
import { type ChatTarget } from "./chatModel";
import { ChatMarkedText } from "./ChatMarkedText";
import { EmojiPicker, MemberPicker } from "./ComposerPicker";
import { applyInput, emptyDraft, mentionText, replaceText, type BeforeEdit, type ChatDraft, type Marker, type ReusedAttachment } from "./chatDraft";
import { skillMarks } from "./projectSkillQuery";
import { useProjectSkills } from "./ProjectSkillPicker";
import { useMobileViewport } from "../../services/mobileViewport";

export { emptyDraft, type ChatDraft } from "./chatDraft";
interface ReplyContext {id:string;sender:string;summary:string;questionTarget?:string}
interface FollowupContext {id:string;summary:string}
// A switch may unmount this composer. Keep references only as long as its exact draft lives.
const references=new WeakMap<ChatDraft,{reply:ReplyContext|null;followup:FollowupContext|null}>();
const limitBytes = 200 * 1024 * 1024;
const temporaryLimit = 1024 * 1024 * 1024;

function mentionQuery(text:string,cursor:number) {
  const match=text.slice(0,cursor).match(/(?:^|[^A-Za-z0-9._+@#-])([@#])([^\s@#，。！？、；：]*)$/);
  return match&&{marker:match[1] as Marker,term:match[2],start:cursor-match[2].length-1};
}

export function ChatComposer({topic, targets, recentKeys=[], draft, update, storedDraft, sent, rendered, thread, archived, switching}:{
  topic:Topic; targets:ChatTarget[]; recentKeys?:string[]; draft:ChatDraft;
  rendered:boolean; thread:{current:HTMLDivElement|null};
  storedDraft:()=>ChatDraft|undefined;
  update:(d:ChatDraft,finish?:boolean)=>void; sent:()=>void; archived:boolean; switching:boolean
}) {
  const input = useRef<HTMLTextAreaElement>(null), picker = useRef<HTMLInputElement>(null);
  const highlight = useRef<HTMLDivElement>(null);
  const edit = useRef<BeforeEdit|null>(null);
  const compositionStart = useRef<number|null>(null);
  const caret = useRef<number|null>(null);
  const [mode,setMode] = useState<Marker|"emoji"|null>(null);
  const [more,setMore]=useState(false);
  const [sheet,setSheet] = useState(false);
  const mobile=useMobileViewport();
  const [composing,setComposing]=useState(false);
  const [cursor,setCursor] = useState(0), [active,setActive] = useState(0);
  const [working,setBusy] = useState(false), [error,setError] = useState("");
  const [followup,setFollowup] = useState<FollowupContext|null>(()=>references.get(draft)?.followup??null);
  const [pendingForward,setPendingForward] = useState<{
    postId:string;summary:string;attachmentCount:number;textOnly:boolean;
  }|null>(null);
  const [pendingDispatch,setPendingDispatch] = useState<{
    postId:string;summary:string;textOnly:boolean;
  }|null>(null);
  const [replyTarget,setReplyTarget]=useState<ReplyContext|null>(()=>references.get(draft)?.reply??null);
  useLayoutEffect(()=>{
    if(replyTarget||followup)references.set(draft,{reply:replyTarget,followup});
    else references.delete(draft);
  },[draft,replyTarget,followup]);
  const [needRecipient,setNeedRecipient] = useState(false);
  const [reedit,setReedit] = useState<{
    postId:string;text:string;recipientKeys:string[];attachments:ReusedAttachment[];
  }|null>(null);
  const submitting = useRef(false);
  const busy=working||!!draft.delivery;
  const disabled = archived || switching;
  const [delayed,delay]=useState(false);
  const receipt=draft.delivery?.id;
  useEffect(()=>{
    delay(false);
    if(!receipt)return;
    const timer=setTimeout(()=>delay(true),Math.max(0,5000-(Date.now()-(draft.delivery?.receivedAt??Date.now()))));
    return ()=>clearTimeout(timer);
  },[receipt,draft.delivery?.receivedAt]);
  useLayoutEffect(()=>{
    if(!receipt || !rendered || switching ||
      !thread.current?.querySelector('[data-message="'+CSS.escape(receipt)+'"]'))return;
    update({...emptyDraft(),requestId:draft.requestId},true);
    setFollowup(null);setReplyTarget(null);setNeedRecipient(false);setReedit(null);setPendingForward(null);
    setMode(null);setSheet(false);setError("");input.current?.focus();
  });
  async function post(path:string,body:object,requestId:string){
    update({...draft,requestId,delivery:{}});
    let id:string;
    try{
      const response=await request<{id:string}>(path,{method:"POST",body});
      if(!response?.id)throw Error("未收到消息回执，重试会沿用原请求号");
      id=response.id;
    }catch(e){
      update({...draft,requestId});
      throw e;
    }
    update({...draft,requestId,delivery:{id,receivedAt:Date.now()}});
    if(input.current?.isConnected)sent();
    else void chatReads.get(topic.id)?.refresh();
  }
  const pickerMarker=mode==="@"||mode==="#"?mode:null;
  const match = mentionQuery(draft.text,cursor);
  const recipients = [...new Map(draft.mentions.filter(mention=>mention.marker==="@").map(({target})=>[target.key,target])).values()];
  const skills=useProjectSkills({topic,field:input,mobile,recipients:recipients.map(row=>row.key),
    disabled:disabled || busy || !!pendingForward || !!pendingDispatch,
    insert:(value,start,end)=>write(replaceText(draft,start,end,value),start+value.length),
    closeOthers:()=>{setMode(null);setSheet(false);},error:setError});
  const projectMarks=skillMarks(draft.text);
  const human = recipients.find(choice=>choice.kind==="human");
  const search=match?.marker===pickerMarker?match.term.toLocaleLowerCase():"";
  const listed=new Set<string>();
  const matches = targets.filter(choice=>{
    if (pickerMarker!=="#" && (choice.referenceOnly || human || recipients.length&&choice.kind==="human" || (pendingForward&&!pendingForward.textOnly||pendingDispatch&&!pendingDispatch.textOnly)&&choice.kind==="human" || listed.has(choice.key))) return false;
    if (![choice.name,choice.engine,choice.detail,choice.project,choice.groupName].join(" ").toLocaleLowerCase().includes(search)) return false;
    listed.add(choice.key);
    return true;
  });
  const recentTargets = recentKeys
    .map(key=>targets.find(t=>t.key===key && !t.referenceOnly && (!human && !(recipients.length && t.kind==="human"))))
    .filter((t):t is ChatTarget=>!!t && !recipients.some(r=>r.key===t.key))
    .slice(0,3);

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
    skills.close();
    caret.current=position;
    edit.current=null;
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
  function stopVoice(){window.dispatchEvent(new Event("ff:voice-stop"));}
  useLayoutEffect(()=>{
    const field=input.current;
    if(!field)return;
    return bindEditor({topic:topic.id,field,draft,targets,preview:setPreview,highlight:markVoice,reply:replyTarget?.id,
      submit:()=>send(undefined,false,true),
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
    const routes=["ff:chat-recipient","ff:chat-followup","ff:chat-reply","ff:chat-forward-compose","ff:chat-dispatch-compose","ff:chat-reedit-ready"];
    routes.forEach(name=>window.addEventListener(name,stopVoice,true));
    form.addEventListener("click",stopOnChange,true);
    form.addEventListener("change",onChange,true);
    return ()=>{
      routes.forEach(name=>window.removeEventListener(name,stopVoice,true));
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
    function onFollowup(event:Event) {
      const {topic:owner,keys,postId,summary}=(event as CustomEvent<{topic:string;keys:string[];postId:string;summary:string}>).detail;
      if (owner!==topic.id || !canSendChat(owner)) return;
      const valid=targets.filter(item=>keys.includes(item.key)&&!item.referenceOnly&&item.kind!=="human");
      if (!valid.length) return;
      event.preventDefault();
      navigation.showWorkspaceSurface("chat");
      if (busy) return;
      if (human) {setError("请先清除草稿中已选的收件人。");return;}
      let next=draft;
      let pos=next.text.length;
      for (const target of valid) {
        if (next.mentions.some(m=>m.marker==="@" && m.target.key===target.key)) continue;
        const prefix=pos>0 && !/\s/.test(next.text[pos-1]) ? " " : "";
        const token="@"+target.name.slice(1)+" ";
        const value=prefix+token;
        next=replaceText(next,pos,pos,value);
        next.mentions.push({marker:"@",target,start:pos+prefix.length});
        pos+=value.length;
      }
      setPendingForward(null);
      setPendingDispatch(null);
      setReplyTarget(null);
      setNeedRecipient(false);
      setFollowup({id:postId,summary});
      if (next!==draft) write(next,pos);
      else input.current?.focus();
    }
    function onReply(event:Event) {
      const {topic:owner,keys,postId,sender,summary,answerChoice}=(event as CustomEvent<{
        topic:string;keys:string[];postId:string;sender:string;summary:string;answerChoice?:boolean;
      }>).detail;
      if (owner!==topic.id || !canSendChat(owner)) return;
      const target=targets.find(item=>keys.includes(item.key)&&!item.referenceOnly);
      if (!target) return;
      event.preventDefault();
      navigation.showWorkspaceSurface("chat");
      if (busy) return;
      if (human && target.key!==human.key || target.kind==="human" && recipients.length && !recipients.some(item=>item.key===target.key)) {
        setError("请先清除草稿中已选的收件人。");return;
      }
      setFollowup(null);
      setPendingForward(null);
      setPendingDispatch(null);
      setNeedRecipient(false);
      setReplyTarget({id:postId,sender,summary,questionTarget:answerChoice?target.key:undefined});
      setError("");
      if (draft.requestId) update({...draft,requestId:undefined});
      if (recipients.some(item=>item.key===target.key)) {input.current?.focus();return;}
      choose(target,"@",false);
    }
    function onForwardCompose(event:Event) {
      const detail=(event as CustomEvent<{
        topic:string;postId:string;summary:string;attachmentCount:number;textOnly:boolean;
      }>).detail;
      if (detail.topic!==topic.id || !canSendChat(detail.topic)) return;
      event.preventDefault();
      navigation.showWorkspaceSurface("chat");
      if (busy) return;
      setFollowup(null);
      setReplyTarget(null);
      setPendingDispatch(null);
      setNeedRecipient(false);
      setPendingForward({
        postId:detail.postId,summary:detail.summary,attachmentCount:detail.attachmentCount,textOnly:detail.textOnly
      });
      setError("");
      setActive(0);
      setMode("@");
      setSheet(mobile);
      if (mobile) input.current?.blur();
      else input.current?.focus();
    }
    function onDispatchCompose(event:Event) {
      const detail=(event as CustomEvent<{
        topic:string;postId:string;summary:string;textOnly:boolean;
      }>).detail;
      if (detail.topic!==topic.id || !canSendChat(detail.topic)) return;
      event.preventDefault();
      navigation.showWorkspaceSurface("chat");
      if (busy) return;
      setFollowup(null);
      setReplyTarget(null);
      setPendingForward(null);
      setNeedRecipient(false);
      setPendingDispatch({postId:detail.postId,summary:detail.summary,textOnly:detail.textOnly});
      setError("");
      setActive(0);
      setMode("@");
      setSheet(mobile);
      if (mobile) input.current?.blur();
      else input.current?.focus();
    }
    function onReeditReady(event:Event) {
      const detail=(event as CustomEvent<{
        topic:string;postId:string;text:string;recipientKeys:string[];attachments:ReusedAttachment[];
      }>).detail;
      if (detail.topic!==topic.id) return;
      setReedit({postId:detail.postId,text:detail.text,recipientKeys:detail.recipientKeys,attachments:detail.attachments});
    }
    window.addEventListener("ff:chat-followup",onFollowup);
    window.addEventListener("ff:chat-reply",onReply);
    window.addEventListener("ff:chat-forward-compose",onForwardCompose);
    window.addEventListener("ff:chat-dispatch-compose",onDispatchCompose);
    window.addEventListener("ff:chat-reedit-ready",onReeditReady);
    return ()=>{
      window.removeEventListener("ff:chat-recipient",address);
      window.removeEventListener("ff:chat-followup",onFollowup);
      window.removeEventListener("ff:chat-reply",onReply);
      window.removeEventListener("ff:chat-forward-compose",onForwardCompose);
      window.removeEventListener("ff:chat-dispatch-compose",onDispatchCompose);
      window.removeEventListener("ff:chat-reedit-ready",onReeditReady);
    };
  });
  useEffect(()=>{setPendingForward(null);setPendingDispatch(null);setNeedRecipient(false);setReedit(null);},[topic.id]);

  function changeText(field:HTMLTextAreaElement) {
    stopVoice();
    const previous=edit.current;
    edit.current=null;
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
  async function send(event?:FormEvent, allowGroupOnly=false, spoken=false) {
    event?.preventDefault();
    if (busy || disabled || submitting.current || !canSendChat(topic.id)) return;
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
    const requestId=draft.requestId??Array.from(crypto.getRandomValues(new Uint8Array(16)),b=>b.toString(16).padStart(2,"0")).join("");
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
    if (event.nativeEvent.isComposing || event.keyCode===229) return;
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
    const layout=()=>{window.dispatchEvent(new Event("ff:voice-layout"));};
    layout();
    return layout;
  },[topic.id]);

  // Smoothly auto-size the mobile input without switching between two jumping layouts.
  function fitMobileDraft(){
    const field=input.current;
    if(!field)return;
    field.style.height="auto";
    if(field.value)field.style.height=field.scrollHeight+"px";
  }
  useLayoutEffect(fitMobileDraft,[mobile,draft.text]);
  useLayoutEffect(()=>{
    const field=input.current;
    if(!field)return;
    const observer=new ResizeObserver(fitMobileDraft);
    observer.observe(field);
    return ()=>{observer.disconnect();field.style.removeProperty("height");};
  },[mobile]);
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
        maxLength={120000} placeholder={switching?"正在切换小组":archived?"此小组已归档":pendingForward?(recipients.length?"输入转发附言（可留空直接转发）":"请 @ 选择转发对象，可附言或直接转发"):mobile?"输入消息":"@ 选收件人 · # 引用成员 · / 引用技能"} value={draft.text}
        aria-expanded={!!pickerMarker || skills.open} aria-controls={skills.open?skills.id:pickerMarker?"chat-recipients":undefined}
        onCompositionStart={event=>{compositionStart.current=event.currentTarget.selectionStart;setComposing(true);}}
        onCompositionEnd={()=>setComposing(false)}
        onScroll={event=>{if(highlight.current)highlight.current.scrollTop=event.currentTarget.scrollTop;}}
        onChange={event=>changeText(event.currentTarget)} onSelect={event=>{skills.selectionChanged(event.currentTarget);setCursor(event.currentTarget.selectionStart);}}
          onPaste={event=>{if(event.clipboardData.files.length){event.preventDefault();addFiles(event.clipboardData.files);}}} onKeyDown={onKey}/>
        <div id="voice-surface" data-available={!disabled&&!busy&&!pendingForward&&!pendingDispatch&&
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
