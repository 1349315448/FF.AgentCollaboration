import {mentionText,replaceText,type ChatDraft} from "./chatDraft";

export function attachmentLimit(draft:ChatDraft, files:File[]) {
  if(files.length+(draft.reusedAttachments?.length??0)>20)return "每条消息最多 20 个附件。";
  if(files.reduce((size,file)=>size+file.size,0)>1024**3)return "临时传输总大小不超过 1 GiB。";
}

function pasteName(draft:ChatDraft,now:Date) {
  const part=(n:number)=>String(n).padStart(2,"0");
  const date=[now.getFullYear(),now.getMonth()+1,now.getDate()].map(part).join("");
  const time=[now.getHours(),now.getMinutes(),now.getSeconds()].map(part).join("");
  const base="pasted-"+date+"-"+time;
  const names=new Set([...draft.files,...draft.reusedAttachments??[]].map(f=>f.name.toLowerCase()));
  let name=base+".txt";
  for(let n=2;names.has(name);n++)name=base+"-"+n+".txt";
  return name;
}

export function planPaste(data:DataTransfer,draft:ChatDraft,human:boolean,now=new Date()) {
  if(data.files.length)return {kind:"files",files:data.files} as const;
  const text=data.getData("text/plain");
  const measured=text.replace(/(?:\r\n?|\n)$/,"");
  const lines=1+(measured.match(/\r\n?|\n/g)?.length??0);
  if(lines<10 && new TextEncoder().encode(measured).length<=2048)return;
  if(human)return {kind:"text",reason:"跨端用户仅支持 8000 字以内的纯文本。",text} as const;
  const file=new File([text],pasteName(draft,now),{type:"text/plain;charset=utf-8"});
  return {kind:"attach",file,lines,text} as const;
}

export interface PasteUndo {
  file:File; text:string; lines:number; before:string; start:number; end:number;
}

export function restorePaste(draft:ChatDraft,paste:PasteUndo,maxLength:number,caret:number) {
  if(!draft.files.includes(paste.file))return;
  // Never replace text typed after the paste, or split a structured recipient.
  const unchanged=draft.text===paste.before;
  let start=unchanged?paste.start:caret;
  let end=unchanged?paste.end:caret;
  for(const m of draft.mentions){
    const after=m.start+mentionText(m).length;
    if(m.start<end && after>start)start=end=after;
  }
  const value=paste.text.replace(/\r\n?/g,"\n");
  if(draft.text.length-(end-start)+value.length>maxLength)return;
  const next=replaceText(draft,start,end,value);
  next.files=draft.files.filter(f=>f!==paste.file);
  return {next,position:start+value.length};
}
