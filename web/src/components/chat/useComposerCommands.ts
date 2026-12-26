import { useLayoutEffect, type RefObject } from "react";
import { bindChatComposer, type Dispatch, type Forward, type Reedit } from "../../services/chatCommands";
import { navigation } from "../../services/navigation";
import { canSendChat } from "../../store/workbenchStore";
import { mentionText, replaceText, type ChatDraft } from "./chatDraft";
import type { ChatTarget } from "./chatModel";

export interface ReplyContext {id:string;sender:string;summary:string;questionTarget?:string}
export interface FollowupContext {id:string;summary:string}
type Options={
  topic:string;input:RefObject<HTMLTextAreaElement|null>;targets:ChatTarget[];recipients:ChatTarget[];
  draft:ChatDraft;blocked:()=>boolean;stopVoice:()=>void;openPicker:()=>void;
  write:(value:ChatDraft,position:number)=>void;setError:(error:string)=>void;
  setPendingDispatch:(value:Dispatch|null)=>void;setPendingForward:(value:Forward|null)=>void;
  setReplyTarget:(value:ReplyContext|null)=>void;setFollowup:(value:FollowupContext|null)=>void;
  setNeedRecipient:(value:boolean)=>void;setReedit:(value:Reedit)=>void;
};

function appendTargets(draft:ChatDraft,targets:ChatTarget[]) {
  let next=draft;
  for(const target of targets) {
    if(next.mentions.some(m=>m.marker==="@" && m.target.key===target.key))continue;
    const pos=next.text.length;
    const prefix=pos && !/\s$/.test(next.text)?" ":"";
    const mention={marker:"@" as const,target,start:pos+prefix.length};
    next=replaceText(next,pos,pos,prefix+mentionText(mention)+" ");
    next.mentions.push(mention);
  }
  return next;
}

export function useComposerCommands(options:Options) {
  const {topic,input,targets,recipients,draft,blocked,stopVoice,openPicker,write,setError,
    setPendingDispatch,setPendingForward,setReplyTarget,setFollowup,setNeedRecipient,setReedit}=options;
  useLayoutEffect(()=>bindChatComposer({topic,accept(command){
    const field=input.current;
    if(!field || !canSendChat(topic))return false;
    if(command.kind==="reedit") {
      stopVoice();
      setReedit(command);
      return true;
    }
    if(blocked())return false;
    if(command.kind==="forward" || command.kind==="dispatch") {
      stopVoice();
      navigation.showWorkspaceSurface("chat");
      setFollowup(null);setReplyTarget(null);setNeedRecipient(false);
      setPendingForward(command.kind==="forward"?command:null);
      setPendingDispatch(command.kind==="dispatch"?command:null);
      setError("");openPicker();
      return true;
    }
    const follow=command.kind==="followup";
    const choices=targets.filter(t=>command.keys.includes(t.key)&&!t.referenceOnly&&(!follow||t.kind!=="human"));
    const first=choices[0];
    if(!first)return false;
    const duplicate=recipients.some(t=>t.key===first.key);
    if((follow||!duplicate) && (recipients.some(t=>t.kind==="human") || first.kind==="human" && recipients.length)) {
      setError("请先清除草稿中已选的收件人。");
      return false;
    }
    const next=appendTargets(draft,follow?choices:[first]);
    if(next.text.length>field.maxLength){setError("消息过长，请先缩短草稿。");return false;}
    stopVoice();
    navigation.showWorkspaceSurface("chat");
    if(command.kind!=="recipient"){
      setPendingForward(null);setPendingDispatch(null);
      const {postId:id,summary}=command;
      setFollowup(follow?{id,summary}:null);
      setReplyTarget(command.kind==="reply"?{id,summary,sender:command.sender,
        questionTarget:command.answerChoice?first.key:undefined}:null);
    }
    setNeedRecipient(false);setError("");
    if(next!==draft)write(next,next.text.length);
    else if(command.kind!=="recipient" && draft.requestId)write({...draft,requestId:undefined},field.selectionStart);
    else field.focus();
    return true;
  }}));
}
