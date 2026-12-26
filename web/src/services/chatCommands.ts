import type { ReusedAttachment } from "../components/chat/chatDraft";

type Source={postId:string;summary:string};
export type Forward=Source & {attachmentCount:number;textOnly:boolean};
export type Dispatch=Source & {textOnly:boolean};
export type Reedit={postId:string;text:string;recipientKeys:string[];attachments:ReusedAttachment[]};

export type ChatCommand =
  | {kind:"recipient";keys:string[]}
  | ({kind:"reply";keys:string[];sender:string;answerChoice?:boolean} & Source)
  | ({kind:"followup";keys:string[]} & Source)
  | ({kind:"forward"} & Forward)
  | ({kind:"dispatch"} & Dispatch)
  | ({kind:"reedit"} & Reedit);

type Receiver={topic:string;accept:(command:ChatCommand)=>boolean};
let current:Receiver|undefined;

export function bindChatComposer(receiver:Receiver) {
  current=receiver;
  return ()=>{if(current===receiver)current=undefined;};
}

// Only the currently mounted composer can claim this command. No retry or DOM fallback.
export function composeChat(topic:string,command:ChatCommand):boolean {
  return current?.topic===topic && current.accept(command);
}
