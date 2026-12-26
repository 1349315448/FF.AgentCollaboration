import {useLayoutEffect, useRef, useState, type RefObject} from "react";
import {applyInput, type BeforeEdit, type ChatDraft} from "./chatDraft";

type Options={
  input:RefObject<HTMLTextAreaElement|null>;
  draft:ChatDraft;mobile:boolean;
  storedDraft:()=>ChatDraft|undefined;
  change:(field:HTMLTextAreaElement,previous:BeforeEdit|null)=>void;
  select:(field:HTMLTextAreaElement)=>void;
  preserve:(next:ChatDraft)=>void;
  begin:()=>void;
};

// The browser owns preedit text. Publish one complete edit, never a series of partial drafts.
export function useComposerInput({input,draft,mobile,storedDraft,change,select,preserve,begin}:Options) {
  const [composing,setComposing]=useState(false);
  const session=useRef<BeforeEdit|null>(null);
  const edit=useRef<BeforeEdit|null>(null);

  useLayoutEffect(()=>{
    const field=input.current!;
    const before=()=>{
      if(!session.current)edit.current={text:field.value,start:field.selectionStart};
    };
    field.addEventListener("beforeinput",before);
    return ()=>field.removeEventListener("beforeinput",before);
  },[input]);

  // Apply external edits (including voice) before caret positioning and the editor's render ACK.
  useLayoutEffect(()=>{
    const field=input.current!;
    if(session.current && session.current.text!==draft.text){
      session.current=null;setComposing(false);
    }
    if(!session.current && field.value!==draft.text){
      edit.current=null;
      field.value=draft.text;
    }
  });

  // Topic removal may precede blur/compositionend. Preserve only the last committed owner.
  const preserveOnUnmount=useRef<()=>void>(()=>{});
  useLayoutEffect(()=>{
    const field=input.current!;
    preserveOnUnmount.current=()=>{
      const previous=session.current;
      if(!previous || draft.delivery || previous.text!==draft.text || field.value===draft.text)return;
      const saved=storedDraft();
      if(!saved || saved===draft)preserve(applyInput(draft,field.value,field.selectionStart,previous));
    };
  });
  useLayoutEffect(()=>()=>preserveOnUnmount.current(),[]);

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

  function start(){
    if(session.current)return;
    const field=input.current!;
    session.current={text:draft.text,start:field.selectionStart};
    edit.current=null;
    begin();
    setComposing(true);
  }
  function finish(){
    const previous=session.current;
    if(!previous)return;
    session.current=null;
    setComposing(false);
    const field=input.current!;
    if(field.value!==draft.text)change(field,previous);
    else select(field);
  }
  return {
    composing,editing:()=>!!session.current,
    reset:()=>{edit.current=null;},
    props:{
      defaultValue:draft.text,
      onCompositionStart:start,onCompositionEnd:finish,onBlur:finish,
      onChange:()=>{
        if(session.current)return;
        const previous=edit.current;
        edit.current=null;
        change(input.current!,previous);
      },
      onSelect:()=>{if(!session.current)select(input.current!);}
    }
  };
}
