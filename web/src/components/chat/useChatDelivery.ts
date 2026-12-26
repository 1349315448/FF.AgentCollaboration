import { useEffect, useLayoutEffect, useState, type RefObject } from "react";
import { request } from "../../services/api";
import { chatReads } from "../../services/navigation";
import { emptyDraft, type ChatDraft } from "./chatDraft";

type Options={
  topic:string;draft:ChatDraft;rendered:boolean;switching:boolean;
  thread:RefObject<HTMLDivElement|null>;input:RefObject<HTMLTextAreaElement|null>;
  update:(draft:ChatDraft,finish?:boolean)=>void;sent:()=>void;onRendered:()=>void;
};

// Keep the request tied to its original draft even if another topic is now mounted.
export function useChatDelivery({topic,draft,rendered,switching,thread,input,update,sent,onRendered}:Options){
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
    onRendered();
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
    else void chatReads.get(topic)?.refresh();
  }
  return {post,delayed,receipt};
}
