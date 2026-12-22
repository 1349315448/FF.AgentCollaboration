import { useState } from "react";
import { engineLogoSvg } from "../../services/engineLogos";
import { navigation } from "../../services/navigation";
import type { Topic } from "../../store/workbenchStore";
import { LeaderFlag } from "../layout/LeaderFlag";
import { WorkspaceIcon } from "../layout/WorkspaceIcon";
import { PaneActions } from "./PaneActions";
import type { DeskMember } from "./WorkstationCard";
import { deskMemberGroups } from "./deskMemberOrder";
import { useWorkDuration } from "./workDuration";

function AgentCard({member}:{member:DeskMember}) {
  const [busy,setBusy]=useState(false);
  const duration=useWorkDuration(member.workingMs,member.workingSince);
  const model=[member.engine,member.model].filter(Boolean).join(" · ");
  const logo=engineLogoSvg(member.engineId);
  const powerLabel=member.online?"关闭终端":"打开终端";
  return <li className="mobile-topic-card mobile-agent-card" data-mobile-agent={member.id} data-supervision={member.supervision}>
    <button type="button" className="mobile-agent-open" onClick={member.open}>
      <span className="mobile-topic-title">
        {member.leader && !member.external && <LeaderFlag/>}
        {logo ? <span className="engine-mini-badge" aria-hidden="true">
          <span className="engine-mini-logo" dangerouslySetInnerHTML={{__html:logo}}/>
          <span className="nav-dot agent-light"/>
        </span> : <span className="nav-dot agent-light" aria-hidden="true"/>}
        <strong>@{member.name}</strong>
        {!!member.inboxCount && <span className="tag-inbox" title={member.inboxCount+" 条待处理"}>{member.inboxCount}</span>}
      </span>
      <span className="mobile-topic-meta"><small title={member.modelTitle??model}>{model}</small></span>
      <span className="mobile-agent-state" title={[member.statusDetail??member.detail,member.badge?.detail].filter(Boolean).join(" · ")}>
        {member.status}{member.badge && <span data-badge={member.badge.tone}> · {member.badge.label}</span>}
        {duration && <span className="mobile-agent-duration"> · {duration.text}</span>}
      </span>
    </button>
    {!member.external && <div className="mobile-agent-actions">
      <button type="button" className="ui-button ui-button--ghost mobile-agent-power" aria-label={powerLabel+" · @"+member.name}
        aria-pressed={member.online} disabled={busy} onClick={async()=>{
          setBusy(true);
          try {await navigation.powerAgent(member.id);}
          finally {setBusy(false);}
        }}><WorkspaceIcon name="power"/></button>
      <PaneActions id={member.id} card/>
    </div>}
  </li>;
}

export function MobileAgentList({topic,members,external,hidden}:{topic?:Topic;members:DeskMember[];external:DeskMember[];hidden:boolean}) {
  const {first,offline}=deskMemberGroups(members);
  const online=members.filter(member=>member.online).length;
  return <section id="workstation-overview" className="mobile-topics mobile-agents" aria-label="成员总览" hidden={hidden}>
    <header className="mobile-topics-header">
      <h1>成员 <small title="在线 / 总数">{online}/{members.length}</small></h1>
      {topic?.status==="active" && <button type="button" className="ui-button ui-button--primary"
        onClick={()=>navigation.addAgent(topic.id)}>＋ 添加 Agent</button>}
    </header>
    <ul className="mobile-topic-list">{[...first,...offline].map(member=><AgentCard key={member.id} member={member}/>)}</ul>
    {!members.length && <p className="mobile-topics-empty">本组还没有 Agent。</p>}
    {external.length>0 && <section className="mobile-agent-external" aria-label="外部协作者">
      <h2>外部协作者</h2>
      <ul className="mobile-topic-list">{external.map(member=><AgentCard key={member.id} member={member}/>)}</ul>
    </section>}
  </section>;
}
