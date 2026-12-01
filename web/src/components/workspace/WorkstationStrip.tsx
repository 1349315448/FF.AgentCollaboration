import { useEffect, useRef } from "react";
import { navigation } from "../../services/navigation";
import { PaneActions } from "./PaneActions";
import type { DeskMember } from "./WorkstationCard";

export function WorkstationStrip({
  members,
  focused,
  topicId,
  canAdd,
  showBack = true,
  id = "workstation-strip",
}:{
  members:DeskMember[];
  focused?:string|null;
  topicId?:string;
  canAdd?:boolean;
  showBack?:boolean;
  id?:string;
}) {
  const selected=useRef<HTMLDivElement>(null);
  useEffect(()=>{selected.current?.scrollIntoView({block:"nearest",inline:"nearest"});},[focused]);
  return <nav id={id} className="workstation-strip" aria-label="Agent 切换与管理">
    {showBack && <button type="button" className="ui-button ui-button--ghost ui-button--compact"
      aria-keyshortcuts="Escape Alt+Escape" onClick={()=>navigation.returnToWorkstations()}>← 返回工位 <kbd>Esc</kbd></button>}
    <div className="workstation-switches">
      {members.map(member=>{
        const isCurrent = member.id===focused;
        return <div key={member.id} className="workstation-chip-group" data-current={isCurrent||undefined}
          data-supervision={member.supervision} data-external={member.external || undefined}
          ref={isCurrent?selected:undefined}>
          <button type="button" className="workstation-chip"
            data-supervision={member.supervision} data-external={member.external || undefined}
            aria-current={isCurrent?"true":undefined}
            title={member.statusDetail??member.status}
            aria-label={(member.external?"联系 @":"@")+member.name+" · "+member.status} onClick={member.open}>
            <span className="nav-dot agent-light" aria-hidden="true"/><span>@{member.name}</span>
          </button>
          {!member.external && <PaneActions id={member.id} card />}
        </div>;
      })}
      {canAdd && topicId && <button type="button" className="ui-button ui-button--ghost ui-button--compact workstation-add-agent"
        title="添加 Agent" aria-label="添加 Agent" onClick={()=>navigation.addAgent(topicId)}>＋ Agent</button>}
    </div>
  </nav>;
}
