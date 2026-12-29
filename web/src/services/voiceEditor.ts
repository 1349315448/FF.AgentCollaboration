import {request} from "./api";
import {selectedTopicId} from "../store/workbenchStore";
import {mentionText,replaceText,type ChatDraft} from "../components/chat/chatDraft";
import type {ChatTarget} from "../components/chat/chatModel";
import {openVoiceView} from "./voiceViews";

export interface Recipient {id:string;name:string;topicId:string;topic:string;project:string;node?:string;version:string}
import type {VoiceEdits} from "./voiceEdits";
export interface Composition {original?:string;body:string;choices:Recipient[];operation:string}
export interface Editor {
  topic:string; field:HTMLTextAreaElement; draft:ChatDraft; targets:ChatTarget[];
  ready:boolean; reply?:string; constrained:boolean;
  write:(draft:ChatDraft,caret:number)=>void;
  preview:(text:string)=>void; highlight?:(value:string)=>void;
  submit:(opId:string)=>Promise<boolean|undefined>;
  storedDraft:()=>ChatDraft|undefined;
  clearIf:(expected:ChatDraft)=>boolean;
}
let current:Editor|undefined;
const rendered=new Set<()=>void>();

// bindEditor runs in a layout effect after ChatComposer restores the caret.
// Wait for this exact draft in the same focused editor, not an arbitrary paint.
function acknowledged(field:HTMLTextAreaElement,draft:ChatDraft,signal:AbortSignal){
  return new Promise<void>((resolve,reject)=>{
    function done(ok=false){
      clearTimeout(timer);
      signal.removeEventListener("abort",cancel);
      rendered.delete(check);
      if(ok)resolve();else reject(Error("点输入框继续，请手动检查"));
    }
    const cancel=()=>done();
    function check(){
      if(signal.aborted || !field.isConnected || document.hidden || selectedTopicId!==draft.voiceTarget?.topicId)
        return cancel();
      const editor=active();
      if(editor?.field===field && editor.draft===draft && field.value===draft.text &&
        document.activeElement===field)done(true);
    }
    const timer=setTimeout(cancel,2500);
    rendered.add(check);
    signal.addEventListener("abort",cancel,{once:true});
    check();
  });
}
export function bindEditor(editor:Editor){
  current=editor;
  rendered.forEach(check=>check());
  return ()=>{if(current===editor)current=undefined;};
}
function active(){
  if(!current?.ready||current.topic!==selectedTopicId||!current.field.isConnected||!current.field.getClientRects().length||
    document.hidden||document.querySelector("dialog:modal"))return;
  return current;
}
export function replyPost(){return active()?.reply;}
export function startDictation(mobile=false){
  const editor=active();
  if(!editor)throw Error("请先打开可编辑的群聊");
  const {field,draft}=editor;
  const start=field.selectionStart,end=field.selectionEnd;
  if(draft.mentions.some(m=>start<m.start+mentionText(m).length&&end>m.start))
    throw Error("请将光标移到成员标记之外");
  const focused=document.activeElement===field;
  // The phone keyboard or microphone prompt may dismiss just the textarea.
  // Only the original selection in this same foreground editor remains writable.
  const focusValid=()=>mobile
    ? document.activeElement===field || document.activeElement===document.body ||
      document.activeElement===field.form?.querySelector(".voice-toggle[data-mode=mic]")
    : !focused || document.activeElement===field;
  const valid=()=>active()?.field===field && focusValid() &&
    current && sameDraft(current.draft,draft) && field.value===draft.text &&
    current.reply===editor.reply && field.selectionStart===start && field.selectionEnd===end;
  return {
    valid,field,
    preview(text:string){if(valid())editor.preview(text);},
    clear(){editor.preview("");},
    insert(text:string){
      if(!valid() || (mobile&&!document.hasFocus()))return "草稿或光标已变更，未插入";
      const next=replaceText(draft,start,end,text);
      if(next.text.length>field.maxLength)return "听写超过消息上限";
      editor.write(next,start+text.length);
      return "已插入";
    }
  };
}

export function address(draft:ChatDraft,target:ChatTarget,to:Recipient,body:string,op:string){
  let next=draft;
  const recipients=draft.mentions.filter(m=>m.marker==="@");
  const existing=recipients[0];
  if(recipients.length>1)throw Error("请先整理原收件人");
  if(existing && existing.target.key!==target.key){
    if(!draft.voiceTarget || existing.target.key!==draft.voiceTarget.id || op!=="replace")
      throw Error("已有其他收件人，未改动草稿");
    next=replaceText(next,existing.start,existing.start+mentionText(existing).length,"");
  }
  if(!next.mentions.some(m=>m.marker==="@")){
    const mention={start:0,marker:"@" as const,target};
    next=replaceText(next,0,0,mentionText(mention)+(/^\s/.test(next.text)?"":" "));
    next.mentions.unshift(mention);
  }
  if(body)next=replaceText(next,next.text.length,next.text.length,(/\s$/.test(next.text)?"":" ")+body);
  return {...next,voiceTarget:to};
}

// GroupChat may allocate a fresh empty placeholder on each render before the first write.
function sameDraft(a?:ChatDraft,b?:ChatDraft){
  const blank=(d?:ChatDraft)=>!!d&&!d.projectPaths?.length&&!d.text&&!d.files.length&&!d.mentions.length&&!d.reuseFrom&&
    !d.reusedAttachments?.length&&!d.requestId&&!d.delivery&&!d.voiceTarget;
  return a===b || blank(a)&&blank(b);
}
export function scene(edits:number){
  const e=active(),m=e?.field;
  const topic=selectedTopicId,draft=e?.draft,start=m?.selectionStart,end=m?.selectionEnd;
  const modal=document.querySelector("dialog:modal");
  return {
    info:{chat:!!e,modal:!!modal,foreground:document.hasFocus()&&!document.hidden,focus:!!m&&document.activeElement===m,
      addressed:draft?.mentions.some(x=>x.marker==="@"),selection:start!==end,attachments:!!(draft?.files.length||draft?.reusedAttachments?.length),
      reply:!!e?.reply,busy:!!current&&!current.ready,edits},
    valid:()=>!document.hidden&&topic===selectedTopicId&&document.querySelector("dialog:modal")===modal&&
      active()?.field===m&&sameDraft(active()?.draft,draft)&&active()?.constrained===e?.constrained&&
      m?.selectionStart===start&&m?.selectionEnd===end
  };
}
export function composeSteps(edit:Composition,previous?:ChatDraft,edits?:VoiceEdits,valid=()=>true){
  const to=edit.choices[0];
  const validate=(signal:AbortSignal)=>request<boolean>("/voice/target",{method:"POST",body:to,signal});
  const source=selectedTopicId;
  const before=active();
  const cross=source!==to.topicId;
  const moving=cross && edit.operation==="replace";
  const conflict="无法跨组改派，请在原组处理草稿";
  let body=edit.body;
  if(edit.operation==="revise" && (cross || !previous || before?.draft!==previous || before.constrained ||
    previous.voiceTarget?.id!==to.id || !body))throw Error("草稿已变化，请手动修改");
  if(moving){
    // A voiceTarget can also be attached to handwritten text. Only the exact draft
    // produced by this call can move, including while the old editor is unmounted.
    if(!before || !previous || previous!==before.draft || before.storedDraft()!==previous ||
       before.field.value!==previous.text || before.constrained || previous.files.length ||
       previous.reuseFrom || previous.reusedAttachments?.length || previous.requestId || previous.delivery ||
       !previous.voiceTarget || previous.voiceTarget.topicId!==source || previous.mentions.length!==1)throw Error(conflict);
    const m=previous.mentions[0];
    if(m.marker!=="@" || m.target.key!==previous.voiceTarget.id)throw Error(conflict);
    body=[replaceText(previous,m.start,m.start+mentionText(m).length,"").text.trim(),body].filter(Boolean).join("\n");
  }
  let written:ChatDraft|undefined;
  const steps=[{label:"核对收件人",run:async(signal:AbortSignal)=>{
    if(!await validate(signal)||!valid()||source!==selectedTopicId||signal.aborted||before&&active()?.field!==before.field)
      throw Error("收件人或小组已变更");
    if(moving && (before?.storedDraft()!==previous || active()?.constrained))throw Error(conflict);
  }}];
  if(cross||!before)steps.push({label:"打开 "+to.topic,run:async(signal:AbortSignal)=>{
    if(!await openVoiceView({topicId:to.topicId,view:"chat"},signal,()=>{}))throw Error("无法打开目标群聊");
  }});
  steps.push({label:"填入草稿",run:async(signal:AbortSignal)=>{
    const editor=active();
    if(!editor||editor.topic!==to.topicId)throw Error("目标小组已变更");
    const {draft,field}=editor;
    const target=editor.targets.find(t=>t.key===to.id&&t.kind==="agent"&&!t.referenceOnly);
    if(!target || (editor.constrained && (cross || !draft.mentions.some(m=>m.marker==="@"&&m.target.key===to.id))))
      throw Error("收件人或引用冲突，请检查草稿");
    if(cross&&(draft.projectPaths?.length||draft.text||draft.files.length||draft.reusedAttachments?.length||draft.mentions.length||draft.reuseFrom||draft.requestId))
      throw Error("目标组已有草稿，未覆盖");
    if((cross||!before)&&!await validate(signal))throw Error("收件人已变化");
    if(signal.aborted||active()?.field!==field||current?.draft.text!==draft.text||current.constrained!==editor.constrained||
       current.draft.files.length!==draft.files.length)throw Error("草稿已变化");
    const saved=editor.storedDraft();
    if(moving && (before?.storedDraft()!==previous || saved && saved!==draft))throw Error(conflict);
    if(edit.operation==="revise" && (draft!==previous || editor.constrained))
      throw Error("草稿已变化，请手动修改");
    if(!cross && before && !valid())throw Error("草稿或选区已变化");
    const local=["edit","remove_last","remove_selection","undo","clear","review","revise"].includes(edit.operation);
    if(local && (!edits||!previous||draft!==previous||cross||editor.constrained))throw Error("请手动检查原稿");
    const base=local?draft:address(draft,target,to,"",edit.operation);
    const next=local?edits!.apply(edit,draft,field):address(draft,target,to,body,edit.operation);
    if(signal.aborted||!sameDraft(active()?.draft,draft))throw Error("操作已取消");
    if(next.text.length>field.maxLength)throw Error("草稿超过消息上限");
    editor.write(next,next.text.length);
    const clean=!editor.constrained && !draft.files.length && !draft.reuseFrom &&
      !draft.reusedAttachments?.length && !draft.requestId && !to.node && edit.operation!=="reply" &&
      (draft===previous || !draft.text && !draft.mentions.length);
    try{
      await acknowledged(field,next,signal);
      if(signal.aborted||active()?.draft!==next||field.value!==next.text)throw Error("未确认草稿");
      if(moving && (!previous || document.activeElement!==field || active()?.constrained ||
         editor.storedDraft()!==next || !before?.clearIf(previous)))throw Error(conflict);
    }catch(error){
      // Roll back this tentative copy only. Never erase a newer edit on either side.
      if(moving)editor.clearIf(next);
      throw error;
    }
    if(clean && edits){
      if(cross||draft!==previous||edit.operation==="replace")edits.reset();
      if(edit.operation!=="replace")edits.record(local||draft===previous?draft:base,next,edit.operation);
      // Show the exact addition without selecting it in the editable textarea.
      if(body && draft.text!==next.text && next.text.includes(body)){
        editor.highlight?.(body);
      }
    }else edits?.reset();
    written=clean?next:undefined;
  }});
  return {steps,result:()=>written};
}

export function insertDraftText(text:string){
  const editor=active();
  if(!editor||!text)return false;
  const {field,draft}=editor;
  let start=field.selectionStart??draft.text.length,end=field.selectionEnd??start;
  if(draft.mentions.some(m=>start<m.start+mentionText(m).length&&end>m.start))
    start=end=draft.text.length;
  const prefix=start>0&&!/\s$/.test(draft.text.slice(0,start))&&draft.mentions.some(m=>start===m.start+mentionText(m).length)?" ":"";
  const next=replaceText(draft,start,end,prefix+text);
  if(next.text.length>field.maxLength)return false;
  editor.write(next,start+prefix.length+text.length);
  field.focus();
  return true;
}

export function confirmable(draft:ChatDraft){
  const editor=active();
  const to=draft.voiceTarget;
  const mark=draft.mentions[0];
  if(!editor || editor.draft!==draft || !document.hasFocus() || editor.field!==document.activeElement ||
     editor.field.value!==draft.text || editor.constrained || draft.delivery || draft.files.length ||
     draft.reusedAttachments?.length || !to || to.node || to.topicId!==editor.topic ||
     draft.mentions.length!==1 || mark.marker!=="@" || mark.target.key!==to.id ||
     !draft.text.slice(mentionText(mark).length).trim() ||
     !editor.targets.some(t=>t.kind==="agent" && !t.referenceOnly && t.key===to.id))return;
  const rect=editor.field.getBoundingClientRect();
  if(rect.top>=innerHeight || rect.bottom<=0 || rect.left>=innerWidth || rect.right<=0)return;
  return editor;
}
