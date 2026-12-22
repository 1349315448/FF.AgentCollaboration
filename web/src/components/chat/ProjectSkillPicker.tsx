import { useEffect, useId, useRef, useState, type KeyboardEvent, type RefObject } from "react";
import { projectSkills, type ProjectSkill } from "../../services/projectSkills";
import { projectKey } from "../../services/navigation";
import { useWorkbench, type Topic } from "../../store/workbenchStore";
import { MemberPicker } from "./ComposerPicker";
import { matchingSkills, skillMarks, skillQuery } from "./projectSkillQuery";

interface Options {
  topic?:Topic;
  field:RefObject<HTMLTextAreaElement|null>;
  recipients:string[];
  mobile:boolean;
  disabled:boolean;
  insert:(value:string,start:number,end:number)=>void;
  closeOthers:()=>void;
  error:(message:string)=>void;
}
type Query={start:number;end:number;term:string;sheet?:boolean};

export function useProjectSkills({topic,field,recipients,mobile,disabled,insert,closeOthers,error}:Options) {
  const {snapshot,selectedTopicId}=useWorkbench();
  const [query,setQuery]=useState<Query|null>(null);
  const [catalog,setCatalog]=useState<ProjectSkill[]>();
  const [failure,setFailure]=useState("");
  const [active,setActive]=useState(0);
  const button=useRef<HTMLButtonElement>(null);
  const open=!!query && !!topic && selectedTopicId===topic.id && !disabled;
  const id="skills-"+useId();
  const engines:string[]=[];
  let unavailable="";
  for (const key of recipients) {
    const agent=snapshot?.windows.find(view=>view.agent.id===key)?.agent;
    const owner=snapshot?.topics.find(t=>t.id===agent?.topicId);
    if (!agent || !topic || !owner || projectKey(owner.project)!==projectKey(topic.project) || agent.dedicatedReadOnly) {
      unavailable="仅同一项目的本机 Agent 可引用技能，请先调整收件人。";
      break;
    }
    engines.push(agent.engine);
  }
  useEffect(()=>{
    if (!open || !topic || unavailable) return;
    const controller=new AbortController();
    setFailure("");setCatalog(undefined);
    projectSkills(topic.id,controller.signal).then(items=>{
      if (!controller.signal.aborted) setCatalog(items);
    },e=>{if (!controller.signal.aborted) setFailure(e.message);});
    return ()=>controller.abort();
  },[open,topic?.id,unavailable]);
  useEffect(()=>{setQuery(null);},[topic?.id,selectedTopicId]);
  useEffect(()=>{
    if (!open || query?.sheet) return;
    const outside=(event:PointerEvent)=>{
      const target=event.target as Element;
      if (target!==field.current && !button.current?.contains(target) && !target.closest(".chat-member-picker")) setQuery(null);
    };
    document.addEventListener("pointerdown",outside);
    return ()=>document.removeEventListener("pointerdown",outside);
  },[open,query?.sheet,field]);

  function change(node:HTMLTextAreaElement) {
    const next=node.selectionStart===node.selectionEnd ? skillQuery(node.value,node.selectionStart) : null;
    setQuery(next);
    if (next) setActive(0);
  }
  const matches=open && !unavailable && catalog ? matchingSkills(catalog,engines,query?.term??"") : [];
  const choices=matches.map(item=>{
    const builtin=item.key.startsWith("platform/");
    return {key:item.key,name:"/"+item.name,kind:"agent" as const,
      groupId:builtin?"platform":"project",groupName:builtin?item.origin:"项目技能",detail:item.title??item.origin};
  });
  function choose(key:string) {
    const input=field.current;
    if (!query || !input || !open) return;
    const {start,end}=query;
    const prefix=start>0 && !/\s/.test(input.value[start-1])?" ":"";
    const value=prefix+"【项目技能："+key+"】"+(/\s/.test(input.value[end]??"")?"":" ");
    if (input.maxLength>0 && input.value.length+value.length-(end-start)>input.maxLength) {
      error("消息过长，请缩短后再引用技能。");
      return;
    }
    setQuery(null);
    insert(value,start,end);
  }
  function onKey(e:KeyboardEvent<HTMLTextAreaElement>) {
    if (!open || e.shiftKey || e.nativeEvent.isComposing || e.keyCode===229) return false;
    if (e.key==="Escape") setQuery(null);
    else if (e.key==="Enter" || e.key==="Tab") {
      if (matches.length) choose((matches[active]??matches[0]).key);
      else if (e.key==="Tab") return false;
    } else if (matches.length && (e.key==="ArrowDown" || e.key==="ArrowUp")) {
      setActive((active+matches.length+(e.key==="ArrowDown"?1:-1))%matches.length);
    } else return false;
    e.preventDefault();
    return true;
  }
  async function validate(text:string) {
    const refs=skillMarks(text);
    if (!refs.length) return;
    if (!topic || unavailable) throw new Error(unavailable || "请先选择项目");
    const valid=matchingSkills(await projectSkills(topic.id),engines,"");
    const invalid=refs.find(ref=>!valid.some(row=>row.key===ref.key));
    if (invalid) throw new Error(invalid.text+" 已失效或并非所有收件人可用，请移除或重选。");
  }
  function selectionChanged(node:HTMLTextAreaElement) {
    if (query && !query.sheet && (node.selectionStart!==query.end || node.selectionEnd!==query.end)) setQuery(null);
  }
  return {open,id,change,onKey,validate,selectionChanged,close:()=>setQuery(null),
    button:<button type="button" className="text-button" ref={button} aria-label="引用技能" title="引用技能 (/)"
      aria-expanded={open} disabled={disabled} onMouseDown={e=>e.preventDefault()} onClick={()=>{
        const node=field.current;
        if (!node || open) {setQuery(null);return;}
        closeOthers();
        setActive(0);
        const current=skillQuery(node.value,node.selectionStart);
        setQuery({...(current??{start:node.selectionStart,end:node.selectionEnd,term:""}),sheet:mobile});
        if (mobile) node.blur(); else node.focus({preventScroll:true});
      }}>/</button>,
    panel:open && query && <MemberPicker id={id} title="选择技能" marker="/" anchor={field} choices={choices}
      empty={unavailable || failure || (!catalog?"正在加载技能…":!catalog.length?"暂无可用技能":query.term?"没有匹配的技能":"所选成员没有共同可用的技能")}
      presentation={mobile?query.sheet?"sheet":"keyboard":"inline"} active={active} setActive={setActive}
      choose={row=>choose(row.key)} close={()=>setQuery(null)} hideKeyboard={()=>{field.current?.blur();setQuery({...query,sheet:true});}}/>
  };
}
