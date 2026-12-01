import { useState } from "react";
import { useEngineQuota } from "../../services/engineQuota";
import { navigation } from "../../services/navigation";
import { WorkspaceIcon } from "../layout/WorkspaceIcon";
import type { AgentSupervision } from "./agentSupervision";
import { PaneActions } from "./PaneActions";
import { WorkstationCubicle } from "./WorkstationCubicle";

export interface DeskMember extends AgentSupervision {
  id:string;
  name:string;
  engine:string;
  engineId?:string;
  model?:string|null;
  quota?:string;
  detail?:string;
  online:boolean;
  leader?:boolean;
  external?:boolean;
  open:()=>void;
}

const statusBadges: Partial<Record<DeskMember["supervision"], string>> = {
  attention: "待介入", review: "待验收", danger: "待核对"
};

export function WorkstationCard({ member, x, y, away }: { member: DeskMember; x: number; y: number; away?: boolean }) {
  const quota = useEngineQuota(member.engineId ?? "");
  const [powerBusy, setPowerBusy] = useState(false);
  const value = member.quota ?? (!quota?.loading && quota?.value !== "—" ? quota?.value : undefined);
  const powerLabel = member.online ? "关闭终端" : "打开终端";
  const badge = statusBadges[member.supervision];
  const label = (member.external ? "联系 @" : "聚焦 @") + member.name + " · " + member.status + (member.leader ? " · 组长" : "");
  const description = ["@" + member.name, member.status, [member.engine, member.model].filter(Boolean).join(" "), value,
    member.detail ?? member.statusDetail].filter(Boolean).join(" · ");
  return <article className="workstation-cubicle" data-workstation={member.id}
    data-supervision={member.supervision} data-leader={member.leader || undefined} data-external={member.external || undefined}
    style={{ left: x, top: y }}>
    <button type="button" className="workstation-open" onClick={member.open} aria-label={label} tabIndex={-1}>
      <WorkstationCubicle agentId={member.id} state={member.supervision} engineId={member.engineId} leader={member.leader} away={away} />
    </button>
    <div className="desk-bubble">
      <div className="desk-bubble-head">
        <button type="button" className="desk-bubble-open" onClick={member.open} aria-label={label} title={description}>
          <span className="nav-dot agent-light" aria-hidden="true"/>
          <strong className="desk-name">@{member.name}</strong>
          {badge && <span className="desk-badge">{badge}</span>}
        </button>
        <div className="desk-bubble-actions">
          {!member.external && <PaneActions id={member.id} card />}
          {!member.external && <button type="button" className="text-button workstation-power" disabled={powerBusy}
            aria-busy={powerBusy || undefined} aria-label={powerLabel + " · @" + member.name} title={powerLabel} aria-pressed={member.online}
            onClick={async event => {
              event.stopPropagation();
              setPowerBusy(true);
              try { await navigation.powerAgent(member.id); }
              finally { setPowerBusy(false); }
            }}><WorkspaceIcon name="power" /></button>}
        </div>
      </div>
      <div className="desk-detail">
        <span className="desk-meta">
          <span>{member.engine}</span>
          {member.model && <span className="desk-model">{member.model}</span>}
          {value && <span className="desk-quota" title={quota?.title}>{value}</span>}
        </span>
      </div>
    </div>
  </article>;
}
