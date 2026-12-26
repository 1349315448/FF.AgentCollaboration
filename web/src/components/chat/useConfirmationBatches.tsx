import { useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import { createPortal } from "react-dom";
import { request } from "../../services/api";
import { navigation } from "../../services/navigation";
import { useWorkbench } from "../../store/workbenchStore";
import { ConfirmationBatch, confirmationGroups, useBatchSelection } from "./ConfirmationBatch";
import type { ChatPost, UserConfirmation } from "./chatModel";

export function useConfirmationBatches(topic:string,posts:ChatPost[],visible:boolean,notice:(message:string)=>void) {
  const {inspectorOpen}=useWorkbench();
  const [previewing,preview]=useState(false);
  const [reviewIds,setReviewIds]=useState<string[]>();
  const [issue,setIssue]=useState<{id:string;message:string;remaining:string[]}>();
  const [busy,setBusy]=useState(false);
  const submitting=useRef(false);
  // A decision response can beat the debounced chat read. Never offer a completed ID again.
  const [settled,setSettled]=useState(new Map<string,UserConfirmation>());
  const current=useMemo(()=>!settled.size?posts:posts.map(post=>{
    const c=post.confirmation;
    const result=c && settled.get(c.id);
    return result?{...post,confirmation:result}:post;
  }),[posts,settled]);
  useEffect(()=>{
    setSettled(previous=>{
      if(!previous.size) return previous;
      const stale=new Set(posts.flatMap(p=>p.confirmation && ["pending","running"].includes(p.confirmation.status)?[p.confirmation.id]:[]));
      const next=new Map([...previous].filter(([id])=>stale.has(id)));
      return next.size===previous.size?previous:next;
    });
  },[posts]);
  const groups=useMemo(()=>confirmationGroups(current),[current]);
  const selection=useBatchSelection(topic,current,groups);
  const anchors=useMemo(()=>new Map(current.filter(p=>p.confirmation).map(p=>[p.confirmation!.id,p.id])),[current]);
  const reviewing=reviewIds?.map(id=>groups.get(id)).find(Boolean);

  async function decide(items:UserConfirmation[],decision:"confirm"|"reject",remember=false) {
    if(submitting.current || !items.length) return;
    if(remember && (decision!=="confirm" || items.some(c=>c.request.kind!=="plugin_call" || c.request.canRemember!==true))) return;
    const ids=items.map(c=>c.id);
    submitting.current=true;
    setBusy(true);
    setIssue(undefined);
    let done=0;
    let failedPending=true;
    try {
      for(const id of ids) {
        const result=await request<UserConfirmation>("/topics/"+topic+"/confirmations/"+id+"/decide",{
          method:"POST",body:{decision,...(remember?{remember:true}:{})}
        });
        if(result.id!==id) throw new Error("回执与确认项不一致，请刷新核对");
        if(["completed","rejected","failed"].includes(result.status))
          setSettled(prev=>new Map(prev).set(id,result));
        if(result.status!==(decision==="confirm"?"completed":"rejected")) {
          failedPending=result.status==="pending";
          throw new Error(result.result?.summary||"未确认处理结果");
        }
        done++;
      }
      notice("已完成 "+done+" 项");
    } catch(error) {
      const remaining=ids.length-done-(failedPending?0:1);
      const message="已完成 "+done+" 项，第 "+(done+1)+" 项失败已停止，剩余 "+remaining+" 项仍待确认。"+(error as Error).message;
      setIssue({id:ids[done],message,remaining:ids.slice(done+1)});
      notice(message);
    } finally {submitting.current=false;setBusy(false);}
  }

  function review(cards:UserConfirmation[]) {
    preview(false);
    setReviewIds(cards.map(c=>c.id));
    navigation.openInspector();
  }
  function close() {
    setReviewIds(undefined);
    if(inspectorOpen) navigation.toggleInspector();
  }
  useLayoutEffect(()=>{
    if(!reviewIds) return;
    if(!inspectorOpen || !visible || !reviewing) {close();return;}
    const leave=(e:Event)=>{
      if(e.type==="ff:locate-file"||e.type==="ff:open-chat-files")preview(true);
      else setReviewIds(undefined);
    };
    const esc=(event:KeyboardEvent)=>{
      if(event.key!=="Escape" || event.defaultPrevented || event.isComposing)return;
      if(previewing && event.target instanceof Element &&
         event.target.closest(".preview-titlebar:has(.preview-more[aria-expanded=true])"))return;
      event.preventDefault();
      event.stopPropagation();
      if(previewing)preview(false);
      else close();
    };
    const events=["ff:open-chat-files","ff:locate-file","ff:open-document","ff:inspector-section"];
    events.forEach(name=>window.addEventListener(name,leave));
    window.addEventListener("keydown",esc,true);
    return ()=>{
      events.forEach(name=>window.removeEventListener(name,leave));
      window.removeEventListener("keydown",esc,true);
    };
  },[inspectorOpen,visible,reviewIds,reviewing,previewing]);
  const props={...selection,anchors,topic,notice,busy,decide,issue,review};
  const host=reviewing && visible && inspectorOpen && document.getElementById("inspector-shell");
  const toolbar=previewing&&host&&host.querySelector("#inspector-toolbar-host");
  const drawer=host && reviewing && createPortal(<>
    <ConfirmationBatch {...props} cards={reviewing} close={close} previewing={previewing}/>
    {toolbar&&createPortal(<button type="button" className="ui-button ui-button--ghost ui-button--compact return-review"
      onClick={()=>preview(false)}>← 返回复核</button>,toolbar)}
  </>,host);
  return {props,groups,drawer,current};
}
