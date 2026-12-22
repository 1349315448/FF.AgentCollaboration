import { Fragment, useEffect, useRef, type RefObject } from "react";
import { engineLogoSvg } from "../../services/engineLogos";
import { navigation } from "../../services/navigation";
import { LeaderFlag } from "../layout/LeaderFlag";
import { PaneActions } from "./PaneActions";
import type { DeskMember } from "./WorkstationCard";
import { useWorkDuration } from "./workDuration";
import { deskMemberGroups } from "./deskMemberOrder";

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
  const leader=member.leader && !member.external;
  const tileHint = tileOpen === false ? "已收起，点击展开窗口" : undefined;
  const title = [member.statusDetail ?? member.status, member.badge?.detail, duration ? (duration.paused ? "已工作（暂停）" : "已工作") + " " + duration.text : undefined, tileHint].filter(Boolean).join(" · ");
  return <div className="workstation-chip-group" data-current={isCurrent||undefined}
    data-tile-open={tileOpen===undefined?undefined:String(tileOpen)}
    data-supervision={member.supervision} data-external={member.external || undefined}
    data-working={!member.external && duration ? "true" : undefined}
    data-long={!member.external && duration?.long ? "true" : undefined}
    data-paused={!member.external && duration?.paused ? "true" : undefined}
    ref={isCurrent?selectedRef:undefined}>
    <button type="button" className="workstation-chip"
      data-supervision={member.supervision} data-external={member.external || undefined}
      aria-current={isCurrent?"true":undefined}
      title={title}
      aria-label={(member.external?"联系 @":"@")+member.name+(leader?" · 组长":"")+" · "+member.status+(duration?" "+duration.text:"")+(tileHint?" · "+tileHint:"")} onClick={member.open}>
      {leader && <LeaderFlag />}
      {engineLogoSvg(member.engineId) ? <span className="engine-mini-badge engine-mini-badge--xs" aria-hidden="true">
        <span className="engine-mini-logo" dangerouslySetInnerHTML={{__html:engineLogoSvg(member.engineId)!}}/>
        <span className="nav-dot agent-light"/>
      </span> : <span className="nav-dot agent-light" aria-hidden="true"/>}
      <span className="workstation-chip-name">@{member.name}</span>
      {!member.external && duration && <span className="workstation-chip-duration" data-long={duration.long || undefined} data-paused={duration.paused || undefined}>{duration.text}</span>}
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
  const switches=useRef<HTMLDivElement>(null);
  const {first:firstGroup,offline,leader}=deskMemberGroups(members);
  const ordered=[...firstGroup,...offline];
  const selectedPosition=ordered.findIndex(member=>member.id===focused);
  const openedSet=openedIds ? new Set(openedIds) : null;
  const collapsedCount=openedSet ? members.filter(m=>!m.external && !openedSet.has(m.id)).length : 0;
  useEffect(()=>{selected.current?.scrollIntoView({block:"nearest",inline:"nearest"});},[focused,selectedPosition]);
  useEffect(()=>{
    const scroller=switches.current;
    if (!scroller) return;
    function update() {
      if (!scroller) return;
      const {scrollLeft,scrollWidth,clientWidth} = scroller;
      scroller.parentElement?.toggleAttribute("data-overflow-before",scrollLeft>1);
      scroller.parentElement?.toggleAttribute("data-overflow-after",scrollLeft+clientWidth<scrollWidth-1);
    }
    function wheel(event:WheelEvent) {
      if (!scroller || event.ctrlKey || Math.abs(event.deltaX)>=Math.abs(event.deltaY)) return;
      const step=event.deltaY*(event.deltaMode===1 ? 20 : event.deltaMode===2 ? scroller.clientWidth : 1);
      const before=scroller.scrollLeft;
      scroller.scrollLeft+=step;
      if (scroller.scrollLeft!==before) event.preventDefault();
    }
    const observer=new ResizeObserver(update);
    observer.observe(scroller);
    for (const child of scroller.children) observer.observe(child);
    scroller.addEventListener("scroll",update);
    scroller.addEventListener("wheel",wheel,{passive:false});
    update();
    return ()=>{
      observer.disconnect();
      scroller.removeEventListener("scroll",update);
      scroller.removeEventListener("wheel",wheel);
    };
  },[members.length,firstGroup.length,leader?.id,collapsedCount,canAdd,topicId]);
  return <nav id={id} className="workstation-strip" aria-label="Agent 切换与管理">
    {showBack && <button type="button" className="ui-button ui-button--ghost ui-button--compact"
      aria-keyshortcuts="Escape Alt+Escape" onClick={()=>navigation.returnToWorkstations()}>
      <span>← 返回<span className="workstation-back-target">工位</span></span> <kbd>Esc</kbd>
    </button>}
    <div className="workstation-switch-viewport">
    <div className="workstation-switches" ref={switches}>
      {ordered.map((member,index)=>(
        <Fragment key={member.id}>
        {index===firstGroup.length && firstGroup.length>0 && <span className="workstation-switch-separator" aria-hidden="true"/>}
        <WorkstationStripChip key={member.id} member={member} isCurrent={member.id===focused}
          tileOpen={openedSet && !member.external ? openedSet.has(member.id) : undefined}
          selectedRef={selected} />
        </Fragment>
      ))}
      {collapsedCount > 0 && <button type="button" className="ui-button ui-button--ghost ui-button--compact workstation-add-agent"
        title={"还有 " + collapsedCount + " 个 Agent 窗口已收起，点击全部展开"} onClick={()=>navigation.expandAllTiles()}>展开全部 (+{collapsedCount})</button>}
      {canAdd && topicId && <button type="button" className="ui-button ui-button--ghost ui-button--compact workstation-add-agent"
        title="添加 Agent" aria-label="添加 Agent" onClick={()=>navigation.addAgent(topicId)}>＋ Agent</button>}
    </div>
    </div>
  </nav>;
}
