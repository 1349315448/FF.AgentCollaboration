import { useEffect, useRef, type RefObject } from "react";
import { navigation } from "../../services/navigation";
import { PaneActions } from "./PaneActions";
import type { DeskMember } from "./WorkstationCard";
import { useWorkDuration } from "./workDuration";

function WorkstationStripChip({
  member,
  isCurrent,
  tileOpen,
  selectedRef,
}: {
  member: DeskMember;
  isCurrent: boolean;
  tileOpen?: boolean;
  selectedRef?: RefObject<HTMLDivElement | null>;
}) {
  const duration = useWorkDuration(member.workingMs, member.workingSince);
  const idleSlotText = member.supervision === "offline" ? "离线"
    : member.supervision === "starting" ? "开机中"
    : member.supervision === "reading" ? "查看中"
    : "空闲";
  const tileHint = tileOpen === false ? "已收起，点击展开窗口" : undefined;
  const title = [member.statusDetail ?? member.status, duration ? (duration.paused ? "已工作（暂停）" : "已工作") + " " + duration.text : undefined, tileHint].filter(Boolean).join(" · ");
  return <div className="workstation-chip-group" data-current={isCurrent||undefined}
    data-tile-open={tileOpen===undefined?undefined:String(tileOpen)}
    data-supervision={member.supervision} data-external={member.external || undefined}
    ref={isCurrent?selectedRef:undefined}>
    <button type="button" className="workstation-chip"
      data-supervision={member.supervision} data-external={member.external || undefined}
      aria-current={isCurrent?"true":undefined}
      title={title}
      aria-label={(member.external?"联系 @":"@")+member.name+" · "+member.status+(duration?" "+duration.text:"")+(tileHint?" · "+tileHint:"")} onClick={member.open}>
      <span className="nav-dot agent-light" aria-hidden="true"/>
      <span className="workstation-chip-name">@{member.name}</span>
      {!member.external && <span className="work-duration work-duration--chip"
        data-empty={!duration || undefined}
        data-long={duration?.long || undefined}
        data-paused={duration?.paused || undefined}>{duration ? duration.text : idleSlotText}</span>}
    </button>
    {!member.external && <PaneActions id={member.id} card />}
  </div>;
}

export function WorkstationStrip({
  members,
  focused,
  openedIds,
  topicId,
  canAdd,
  showBack = true,
  id = "workstation-strip",
}:{
  members:DeskMember[];
  focused?:string|null;
  openedIds?:string[];
  topicId?:string;
  canAdd?:boolean;
  showBack?:boolean;
  id?:string;
}) {
  const selected=useRef<HTMLDivElement>(null);
  useEffect(()=>{selected.current?.scrollIntoView({block:"nearest",inline:"nearest"});},[focused]);
  const openedSet=openedIds ? new Set(openedIds) : null;
  const collapsedCount=openedSet ? members.filter(m=>!m.external && !openedSet.has(m.id)).length : 0;
  return <nav id={id} className="workstation-strip" aria-label="Agent 切换与管理">
    {showBack && <button type="button" className="ui-button ui-button--ghost ui-button--compact"
      aria-keyshortcuts="Escape Alt+Escape" onClick={()=>navigation.returnToWorkstations()}>← 返回工位 <kbd>Esc</kbd></button>}
    <div className="workstation-switches">
      {members.map(member=>(
        <WorkstationStripChip key={member.id} member={member} isCurrent={member.id===focused}
          tileOpen={openedSet && !member.external ? openedSet.has(member.id) : undefined}
          selectedRef={selected} />
      ))}
      {collapsedCount > 0 && <button type="button" className="ui-button ui-button--ghost ui-button--compact workstation-add-agent"
        title={"还有 " + collapsedCount + " 个 Agent 窗口已收起，点击全部展开"} onClick={()=>navigation.expandAllTiles()}>展开全部 (+{collapsedCount})</button>}
      {canAdd && topicId && <button type="button" className="ui-button ui-button--ghost ui-button--compact workstation-add-agent"
        title="添加 Agent" aria-label="添加 Agent" onClick={()=>navigation.addAgent(topicId)}>＋ Agent</button>}
    </div>
  </nav>;
}
