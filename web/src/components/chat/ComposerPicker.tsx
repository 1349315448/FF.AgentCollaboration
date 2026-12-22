import { Fragment, useLayoutEffect, useRef, useState, type CSSProperties, type ReactNode, type RefObject } from "react";
import { createPortal } from "react-dom";
import { activityLabels, projectKey } from "../../services/navigation";
import { WorkspaceIcon } from "../layout/WorkspaceIcon";
import type { ChatTarget } from "./chatModel";

const emojis = ["👍","✅","👀","🙌","🎉","💡","🚀","🧪","⚠️","🔧","📝","🙏","😊","🤔","💬","📎"];

export function EmojiPicker({choose}:{choose:(emoji:string)=>void}) {
  return <div className="chat-popover chat-emojis" aria-label="表情">
    {emojis.map(emoji=><button type="button" key={emoji} onClick={()=>choose(emoji)}>{emoji}</button>)}
  </div>;
}

interface MemberPickerProps {
  id:string; marker:"@"|"#"|"/"; empty?:string; choices:ChatTarget[]; active:number;
  setActive:(index:number)=>void; choose:(member:ChatTarget)=>void;
  presentation?:"inline"|"keyboard"|"sheet";
  anchor?:RefObject<HTMLTextAreaElement|null>;
  close?:()=>void;
  hideKeyboard?:()=>void;
  title?:string;
  selectedKeys?:string[];
  maxSelected?:number;
  disabled?:boolean;
  footer?:ReactNode;
}

export function MemberPicker({id,marker,empty,choices,active,setActive,choose,presentation="inline",anchor,close,hideKeyboard,title:customTitle,selectedKeys,maxSelected,disabled,footer}:MemberPickerProps) {
  const viewport=useRef<HTMLDivElement>(null);
  const dialog=useRef<HTMLDialogElement>(null);
  const hovered=useRef<number|null>(null);
  const [more,setMore]=useState(false);
  const [filter,setFilter]=useState("");
  const [position,setPosition]=useState<CSSProperties>();
  const multi=selectedKeys!==undefined;
  const noun=marker==="/"?"技能":"成员";
  const title=customTitle??(marker==="@"?"选择收件人":"引用成员");
  const shown=presentation==="sheet" && filter.trim() ? choices.filter(member=>
    [member.name,member.engine,member.project,member.groupName,member.detail].join(" ").toLocaleLowerCase().includes(filter.trim().toLocaleLowerCase())) : choices;
  useLayoutEffect(()=>{
    if (presentation==="sheet") dialog.current?.showModal();
    if (presentation==="inline") return;
    const visual=window.visualViewport;
    function place() {
      const top=visual?.offsetTop??0, left=visual?.offsetLeft??0;
      const height=visual?.height??window.innerHeight, width=visual?.width??window.innerWidth;
      const edge=top+height-8;
      if (presentation==="sheet") {
        setPosition({bottom:window.innerHeight-edge,maxHeight:Math.min(480,Math.max(0,height-16))});
        return;
      }
      const above=(anchor?.current?.getBoundingClientRect().top??edge)-4;
      const bottom=above-top<130 ? edge : Math.min(edge,above);
      setPosition({left:left+8,width:Math.max(0,width-16),bottom:window.innerHeight-bottom,maxHeight:Math.max(0,Math.min(320,bottom-top-8))});
    }
    place();
    visual?.addEventListener("resize",place);
    visual?.addEventListener("scroll",place);
    window.addEventListener("resize",place);
    return ()=>{
      visual?.removeEventListener("resize",place);
      visual?.removeEventListener("scroll",place);
      window.removeEventListener("resize",place);
    };
  },[presentation,anchor]);
  function measure() {
    const list=viewport.current;
    if (list) setMore(list.scrollHeight-list.scrollTop-list.clientHeight>1);
  }
  useLayoutEffect(()=>{
    const list=viewport.current!;
    measure();
    const observer=new ResizeObserver(measure);
    observer.observe(list);
    return ()=>observer.disconnect();
  },[shown.length,presentation]);
  useLayoutEffect(()=>{
    const list=viewport.current!;
    const row=list.querySelectorAll('[role="option"]').item(active);
    if (row && hovered.current!==active) {
      const top=list.getBoundingClientRect().top+list.clientTop;
      const bounds=row.getBoundingClientRect();
      if (bounds.top<top) list.scrollTop+=bounds.top-top;
      else if (bounds.bottom>top+list.clientHeight) list.scrollTop+=bounds.bottom-top-list.clientHeight;
    }
    hovered.current=null;
    measure();
  },[active]);
  function closeSheet() {
    if (disabled) return;
    dialog.current?.close();
    close?.();
  }
  const panel=<div className="chat-popover chat-member-picker" data-presentation={presentation} data-multi={multi||undefined} style={presentation==="keyboard"?position:undefined}>
    {presentation!=="inline" && <header className="chat-member-picker-header">
      <strong>{title}</strong>
      {presentation==="keyboard" && <button type="button" onMouseDown={e=>e.preventDefault()}
        onClick={hideKeyboard}>收起键盘</button>}
      <button type="button" aria-label={"关闭"+noun+"选择"} disabled={disabled} onClick={closeSheet}><WorkspaceIcon name="close"/></button>
    </header>}
    {presentation==="sheet" && <input className="chat-member-search" type="search" aria-label={"搜索"+noun} placeholder={"搜索"+noun}
      value={filter} disabled={disabled} onChange={event=>{setFilter(event.currentTarget.value);setActive(0);}}/>}
    <div ref={viewport} className="chat-member-options" id={id} role={multi?"group":"listbox"}
      aria-label={title} onScroll={measure}>
      {shown.length ? shown.map((member,index)=>{
        const newProject = Boolean(member.project && (index===0 || projectKey(member.project)!==projectKey(shown[index-1].project??"")));
        const newGroup = index===0 || member.groupId!==shown[index-1].groupId;
        const hasProject = Boolean(member.project);
        const labelText=marker+member.name.slice(1);
        const checked=multi && selectedKeys.includes(member.key);
        const limitReached=multi && maxSelected!=null && selectedKeys.length>=maxSelected && !checked;
        return <Fragment key={(member.groupId??"users")+":"+member.key}>
          {newProject && <div className="chat-member-project" data-first={index===0||undefined} role="presentation" title={member.project}>
            <WorkspaceIcon name="files"/>
            <span>{member.project!.split(/[\\/]/).filter(Boolean).at(-1)??member.project}</span>
          </div>}
          {newGroup && <div className="chat-member-divider" data-nested={hasProject||undefined} role="presentation">
            <span>{member.groupName||"跨端用户"}</span>
          </div>}
          {multi ? <label className="chat-recipient chat-recipient--check" data-activity={member.activity} data-nested={hasProject||undefined}
            data-selected={checked||undefined}>
            <input type="checkbox" aria-label={labelText} checked={checked} disabled={disabled||limitReached} onChange={()=>choose(member)}/>
            <span className="chat-recipient-main">
              {member.linked ? <span className="chat-member-link" role="img" aria-label="协作成员"><WorkspaceIcon name="network"/></span>
                : member.activity&&<span className="nav-dot" aria-hidden="true"/>}
              <span className="chat-recipient-name" title={member.name}>{labelText}</span>
              {(member.detail||member.engine)&&<small title={member.detail??member.engine}>{member.detail??member.engine}</small>}
            </span>
            {member.activity&&<small className="chat-recipient-status">{member.status??activityLabels[member.activity]}</small>}
          </label> : <button type="button" role="option" aria-selected={active===index}
            className="chat-recipient" data-activity={member.activity} data-nested={hasProject||undefined}
            onMouseDown={e=>e.preventDefault()} onMouseMove={()=>{if(index!==active){hovered.current=index;setActive(index);}}}
            onClick={()=>{dialog.current?.close();choose(member);}}>
            <span className="chat-recipient-main">
              {member.linked ? <span className="chat-member-link" role="img" aria-label="协作成员"><WorkspaceIcon name="network"/></span>
                : member.activity&&<span className="nav-dot" aria-hidden="true"/>}
              <span className="chat-recipient-name" title={member.name}>{labelText}</span>
              {(member.detail||member.engine)&&<small title={member.detail??member.engine}>{member.detail??member.engine}</small>}
            </span>
            {member.activity&&<small className="chat-recipient-status">{member.status??activityLabels[member.activity]}</small>}
          </button>}
        </Fragment>;
      }) : <p>{empty??(marker==="@"?"没有匹配的收件人":"没有匹配的"+noun)}</p>}
    </div>
    {more && <button type="button" className="chat-members-more" aria-label={"查看更多"+noun}
      onMouseDown={e=>e.preventDefault()} onClick={()=>{const list=viewport.current!;list.scrollTop+=list.clientHeight;}}>
      <WorkspaceIcon name="down"/>
    </button>}
    {footer && <footer className="chat-member-picker-footer">{footer}</footer>}
  </div>;
  if (presentation==="inline") return panel;
  return createPortal(presentation==="sheet" ? <dialog ref={dialog} className="chat-member-dialog" aria-label={title} style={position}
    onCancel={event=>{event.preventDefault();closeSheet();}} onClick={event=>{if(event.target===event.currentTarget) closeSheet();}}>
    {panel}
  </dialog> : panel,document.body);
}
