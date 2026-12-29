import {useEffect,useState,type ClipboardEvent,type RefObject} from "react";
import {toast} from "../../services/feedback";
import type {ChatDraft} from "./chatDraft";
import {attachmentLimit,planPaste,restorePaste,type PasteUndo} from "./chatPaste";

interface Options {
  topic:string; draft:ChatDraft; input:RefObject<HTMLTextAreaElement|null>;
  disabled:boolean; busy:boolean; editing:()=>boolean; human:boolean; textOnly:boolean;
  update:(draft:ChatDraft)=>void; write:(draft:ChatDraft,caret:number)=>void;
  setError:(reason:string)=>void; stopVoice:()=>void;
}

export function useChatPaste({topic,draft,input,disabled,busy,editing,human,textOnly,
  update,write,setError,stopVoice}:Options){
  const [paste,setPaste]=useState<PasteUndo>();
  const canRestore=paste && draft.files.includes(paste.file);
  useEffect(()=>{if(paste && !canRestore)setPaste(undefined);},[paste,canRestore]);
  useEffect(()=>setPaste(undefined),[topic]);

  function revertPaste(){
    if(!paste || !canRestore || busy || disabled || editing() || !input.current)return;
    const restored=restorePaste(draft,paste,input.current.maxLength,input.current.selectionStart);
    if(!restored){toast("文字超出输入框上限，已保留附件。","error");return;}
    stopVoice();
    write(restored.next,restored.position);
  }
  function addFiles(files:FileList | File[]) {
    if(disabled||busy)return;
    const combined = [...draft.files,...Array.from(files)];
    const reason=attachmentLimit(draft,combined);
    if(reason){setError(reason);return false;}
    stopVoice();
    update({...draft,files:combined,requestId:undefined});setError("");
    return true;
  }

  function onPaste(event:ClipboardEvent<HTMLTextAreaElement>){
    if(disabled || busy)return;
    if(!event.clipboardData.files.length && (textOnly || editing()))return;
    const plan=planPaste(event.clipboardData,draft,human);
    if(!plan)return;
    if(plan.kind==="files"){event.preventDefault();addFiles(plan.files);return;}
    const {selectionStart:start,selectionEnd:end,maxLength}=event.currentTarget;
    if(plan.kind==="attach" && addFiles([plan.file])){
      event.preventDefault();
      setPaste({...plan,before:draft.text,start,end});
      return;
    }
    // Keep native paste and undo when possible. Never allow silent truncation.
    if(draft.text.length-(end-start)+plan.text.replace(/\r\n?/g,"\n").length>maxLength){
      event.preventDefault();
      toast((plan.kind==="text"?plan.reason:"")+"文字超出输入框上限，请从剪贴板分段粘贴。","error");
    }else if(plan.kind==="text")toast(plan.reason);
  }
  const notice=canRestore && <div className="chat-followup-bar" role="status">
      <span title={paste.file.name}>已将粘贴长文转为附件（{paste.lines} 行 · {(paste.file.size/1024).toFixed(2)} KB）</span>
      <button type="button" className="text-button" disabled={busy||disabled||editing()} onClick={revertPaste}>改回文字</button>
    </div>;
  return {addFiles,onPaste,notice};
}
