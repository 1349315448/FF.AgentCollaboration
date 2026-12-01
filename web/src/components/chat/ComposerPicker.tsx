import { Fragment, useLayoutEffect, useRef, useState } from "react";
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
  id:string; marker:"@"|"#"; choices:ChatTarget[]; active:number;
  setActive:(index:number)=>void; choose:(member:ChatTarget)=>void;
}

export function MemberPicker({id,marker,choices,active,setActive,choose}:MemberPickerProps) {
  const viewport=useRef<HTMLDivElement>(null);
  const hovered=useRef<number|null>(null);
  const [more,setMore]=useState(false);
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
  },[choices.length]);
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
  return <div className="chat-popover chat-member-picker">
    <div ref={viewport} className="chat-member-options" id={id} role="listbox"
      aria-label={marker==="@"?"选择收件人":"引用成员"} onScroll={measure}>
      {choices.length ? choices.map((member,index)=>{
        const newProject = Boolean(member.project && (index===0 || projectKey(member.project)!==projectKey(choices[index-1].project??"")));
        const newGroup = index===0 || member.groupId!==choices[index-1].groupId;
        const hasProject = Boolean(member.project);
        return <Fragment key={(member.groupId??"users")+":"+member.key}>
          {newProject && <div className="chat-member-project" data-first={index===0||undefined} role="presentation" title={member.project}>
            <WorkspaceIcon name="files"/>
            <span>{member.project!.split(/[\\/]/).filter(Boolean).at(-1)??member.project}</span>
          </div>}
          {newGroup && <div className="chat-member-divider" data-nested={hasProject||undefined} role="presentation">
            <span>{member.groupName||"跨端用户"}</span>
          </div>}
          <button type="button" role="option" aria-selected={active===index}
            className="chat-recipient" data-activity={member.activity} data-nested={hasProject||undefined}
            onMouseDown={e=>e.preventDefault()} onMouseMove={()=>{if(index!==active){hovered.current=index;setActive(index);}}}
            onClick={()=>choose(member)}>
            <span className="chat-recipient-main">
              {member.linked ? <span className="chat-member-link" role="img" aria-label="协作成员"><WorkspaceIcon name="network"/></span>
                : member.activity&&<span className="nav-dot" aria-hidden="true"/>}
              <span className="chat-recipient-name" title={member.name}>{marker+member.name.slice(1)}</span>
              {(member.detail||member.engine)&&<small title={member.detail??member.engine}>{member.detail??member.engine}</small>}
            </span>
            {member.activity&&<small className="chat-recipient-status">{member.status??activityLabels[member.activity]}</small>}
          </button>
        </Fragment>;
      }) : <p>{marker==="@"?"没有匹配的收件人":"没有匹配的成员"}</p>}
    </div>
    {more && <button type="button" className="chat-members-more" aria-label="查看更多成员"
      onMouseDown={e=>e.preventDefault()} onClick={()=>{const list=viewport.current!;list.scrollTop+=list.clientHeight;}}>
      <WorkspaceIcon name="down"/>
    </button>}
  </div>;
}
