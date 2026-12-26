import type {Recipient} from "../../services/voiceEditor";
import type { ChatTarget } from "./chatModel";

export type Marker = "@"|"#";
interface Mention { start:number; target:ChatTarget; marker:Marker }
export interface ReusedAttachment { key:string; name:string; expired?:boolean }
export interface ChatDraft { projectPaths?:string[]; voiceTarget?:Recipient; text:string; mentions:Mention[]; files:File[]; reuseFrom?:string; reusedAttachments?:ReusedAttachment[]; requestId?:string; delivery?:{id?:string;receivedAt?:number} }
export interface BeforeEdit { text:string; start:number }

export const mentionText=(mention:Mention)=>mention.marker+mention.target.name.slice(1);
export const emptyDraft=():ChatDraft=>({text:"",mentions:[],files:[]});

export function replaceText(draft:ChatDraft,start:number,end:number,value:string):ChatDraft {
  const shift=value.length-(end-start);
  const mentions=draft.mentions.flatMap(mention=>{
    if (mention.start+mentionText(mention).length<=start) return [mention];
    if (mention.start>=end) return [{...mention,start:mention.start+shift}];
    return [];
  });
  const next={...draft};
  if(next.voiceTarget && !mentions.some(m=>m.marker==="@" && m.target.key===next.voiceTarget?.id))delete next.voiceTarget;
  return {...next,text:draft.text.slice(0,start)+value+draft.text.slice(end),mentions,requestId:undefined};
}

export function applyInput(draft:ChatDraft,text:string,caret:number,previous?:BeforeEdit|null):ChatDraft {
  const old=draft.text;
  if (old===text) return draft;
  if (previous?.text===old) {
    const start=Math.min(previous.start,caret);
    const end=old.length-(text.length-caret);
    if (end>=start && end<=old.length && old.slice(0,start)===text.slice(0,start) && old.slice(end)===text.slice(caret))
      return replaceText(draft,start,end,text.slice(start,caret));
  }
  const minLength=Math.min(old.length,text.length);
  let prefix=0, suffix=0;
  while (prefix<minLength && old[prefix]===text[prefix]) prefix++;
  while (suffix<minLength && old[old.length-1-suffix]===text[text.length-1-suffix]) suffix++;
  // Repeated text can admit several equally short edits. Use the caret to pick the nearest one.
  const retained=Math.min(minLength,prefix+suffix);
  const start=Math.max(retained-suffix,Math.min(prefix,retained,caret));
  const tail=retained-start;
  return replaceText(draft,start,old.length-tail,text.slice(start,text.length-tail));
}
