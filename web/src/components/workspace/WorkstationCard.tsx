import { useState } from "react";
import { useEngineQuota } from "../../services/engineQuota";
import { navigation } from "../../services/navigation";
import { WorkspaceIcon } from "../layout/WorkspaceIcon";
import type { OfficeStyle } from "../../services/officeStyle";
import type { AgentSupervision } from "./agentSupervision";
import { PaneActions } from "./PaneActions";
import { WorkstationCubicle } from "./WorkstationCubicle";
import { useWorkDuration } from "./workDuration";

export interface DeskMember extends AgentSupervision {
  id:string;
  name:string;
  engine:string;
  engineId?:string;
  project?:string;
  model?:string|null;
  modelTitle?:string;
  quotaModel?:string|null;
  quota?:string;
  detail?:string;
  online:boolean;
  leader?:boolean;
  external?:boolean;
  workingMs?:number|null;
  workingSince?:string|null;
  inboxCount?:number;
  open:()=>void;
}

function isLowQuota(value?: string) {
  const match = value?.match(/(\d+(?:\.\d+)?)%/);
  return match ? Number(match[1]) <= 20 : false;
}

export function WorkstationCard({ member, x, y, away, styleMode = "chibi" }: {
  member: DeskMember;
  x: number;
  y: number;
  away?: boolean;
  styleMode?: OfficeStyle;
}) {
  const quota = useEngineQuota(member.external ? "" : member.engineId ?? "",member.project,member.quotaModel);
  const duration = useWorkDuration(member.workingMs, member.workingSince);
  const [powerBusy, setPowerBusy] = useState(false);
  const value = member.external ? member.quota : quota?.value;
  const powerLabel = member.online ? "关闭终端" : "打开终端";
  const badge=member.badge?.label ?? (member.supervision==="reading" ? "查看信息" : member.supervision==="attention" ? member.status : undefined);
  const durationTip = duration ? (duration.paused ? "已工作（等待审批暂停）" : "已工作") + " " + duration.text : undefined;
  const label = (member.external ? "联系 @" : "聚焦 @") + member.name + " · " + member.status + (duration ? " " + duration.text : "") +
    (member.badge ? " · " + member.badge.label : "") + (member.leader ? " · 组长" : "");
  const description = ["@" + member.name, member.status, durationTip, [member.engine, member.model].filter(Boolean).join(" "), value,
    member.detail,member.statusDetail,member.badge?.detail].filter(Boolean).join(" · ");
  return <article className="workstation-cubicle" data-workstation={member.id}
    data-supervision={member.supervision} data-leader={member.leader || undefined} data-external={member.external || undefined}
    style={{ left: x, top: y }}>
    <button type="button" className="workstation-open" onClick={member.open} aria-label={label} tabIndex={-1}>
      <WorkstationCubicle agentId={member.id} state={member.supervision} engineId={member.engineId} leader={member.leader} away={away} styleMode={styleMode} />
    </button>
    <div className="desk-bubble">
      {value && (member.external
        ? <span className="desk-quota desk-quota--float" data-low={isLowQuota(value) || undefined}>{value}</span>
        : <button type="button" className="text-button desk-quota desk-quota--float" data-low={isLowQuota(value) || undefined}
            title={quota?.title} disabled={quota?.loading} aria-label={value + "，点击刷新额度"}
            onClick={async event => {
              event.stopPropagation();
              const {loadQuota} = await import("../../runtime/quota.js");
              loadQuota(member.engineId, true, member.project);
            }}>{value}</button>)}
      <div className="desk-bubble-head">
        <button type="button" className="desk-bubble-open" onClick={member.open} aria-label={label} title={description}>
          <span className="nav-dot agent-light" aria-hidden="true"/>
          <strong className="desk-name">@{member.name}</strong>
          {badge && <span className="desk-badge" data-badge={member.badge?.tone}>{badge}</span>}
          {!badge && duration && <span className="desk-duration" data-long={duration.long || undefined} data-paused={duration.paused || undefined} title={durationTip}>{duration.text}</span>}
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
          {badge && duration && <span className="desk-duration desk-duration--meta" data-long={duration.long || undefined} data-paused={duration.paused || undefined} title={durationTip}>{duration.text}</span>}
          <span>{member.engine}</span>
          {member.model && <span className="desk-model" title={member.modelTitle}>{member.model}</span>}
        </span>
      </div>
    </div>
  </article>;
}
