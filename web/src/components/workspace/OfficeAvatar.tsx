import type { CSSProperties } from "react";
import secretarySprites from "../../assets/sprites/office-secretary-sprites.webp";
import receptionSprites from "../../assets/sprites/office-reception-sprites.webp";
import propsSprites from "../../assets/sprites/office-props-sprites.webp";
import { useAgentAvatar } from "../../services/agentAvatars";
import { engineLogoSvg } from "../../services/engineLogos";

const spriteVars = {
  "--secretary-sheet": `url("${secretarySprites}")`,
  "--reception-sheet": `url("${receptionSprites}")`,
  "--props-sheet": `url("${propsSprites}")`,
} as CSSProperties;

function EnginePinLogo({ engineId }: { engineId?: string }) {
  const svg = engineLogoSvg(engineId);
  if (svg) {
    return <span className="sprite-face-logo" dangerouslySetInnerHTML={{ __html: svg }} />;
  }
  const letter = (engineId?.slice(0, 1) || "A").toUpperCase();
  return <span className="sprite-face-letter">{letter}</span>;
}

/**
 * 2D chibi walking/standing character for the actor overlay layer.
 * Uses the exact same full-head character sprite sheet as the agent's workstation (row 1 = 4-frame walk).
 */
export function ChibiWalkerSprite({
  agentId,
  isLeader,
  engineId,
  walking,
  facingLeft,
  prop,
}: {
  agentId?: string;
  isLeader?: boolean;
  engineId?: string;
  walking?: boolean;
  facingLeft?: boolean;
  prop?: "task" | "report";
}) {
  const isSecretary = engineId === "secretary";
  const avatar = useAgentAvatar(agentId, isLeader);
  const walkerVars = {
    "--secretary-sheet": `url("${secretarySprites}")`,
    "--employee-sheet": `url("${avatar.sprite}")`,
  } as CSSProperties;

  return <div className="sprite-walker"
    data-role={isSecretary ? "secretary" : "employee"}
    data-walking={walking || undefined}
    data-facing={facingLeft ? "left" : "right"}
    style={walkerVars}
    aria-hidden="true">
    <span className="sprite-walker-shadow" />
    <div className="sprite-walker-body">
      <span className="sprite-walker-frame" />
    </div>
    {!isSecretary && engineId && <span className="sprite-engine-pin">
      <EnginePinLogo engineId={engineId} />
    </span>}
    {prop && <span className="sprite-prop-badge" data-prop={prop}>
      {prop === "task" ? "任务" : "汇报"}
    </span>}
  </div>;
}

/**
 * Full 2D illustrated L-shaped company reception desk with integrated OL Secretary.
 * 2x1 sprite sheet: col 0 = secretary smiling at desk, col 1 = empty counter when away.
 */
export function ReceptionDesk({ away, onClick }: { away: boolean; onClick?: () => void }) {
  return <div className="reception-station" data-reception-desk="secretary" data-away={away || undefined} style={spriteVars}>
    <button type="button" className="reception-open" onClick={onClick}
      aria-label="前台小秘书 · 聚焦群聊输入框" title="前台小秘书 · 负责派发任务与回传汇报">
      <span className="reception-sprite" aria-hidden="true" />
      <span className="reception-anchor" data-secretary-anchor="" aria-hidden="true" />
    </button>
    <div className="reception-label" aria-hidden="true">
      <span className="reception-dot" />
      <span>前台 · 小秘书</span>
    </div>
  </div>;
}

/**
 * Decorative 2D isometric office furniture prop from the 2x2 props atlas.
 */
export function OfficeProp({
  kind,
  className,
}: {
  kind: "plant" | "coffee" | "cabinet" | "lounge";
  className?: string;
}) {
  return <span className={`office-prop ${className ?? ""}`} data-prop={kind} style={spriteVars} aria-hidden="true" />;
}
