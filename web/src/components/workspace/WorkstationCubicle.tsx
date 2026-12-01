import { useId, type CSSProperties } from "react";
import cubicleSprites from "../../assets/sprites/office-cubicle-sprites.png";
import chairBackSprite from "../../assets/sprites/office-chair-back.png";
import { useAgentAvatar } from "../../services/agentAvatars";
import { engineLogoSvg } from "../../services/engineLogos";
import type { Supervision } from "./agentSupervision";

function ChairLogo({ engineId }: { engineId?: string }) {
  const svg = engineLogoSvg(engineId);
  if (svg) {
    return <span className="cubicle-chair-logo-svg" dangerouslySetInnerHTML={{ __html: svg }} />;
  }
  const letter = (engineId?.slice(0, 1) || "A").toUpperCase();
  return <span className="cubicle-chair-logo-letter">{letter}</span>;
}

/**
 * Layered 2D game-art workstation cubicle:
 *  1. Empty cubicle base (top-left cell of office-cubicle-sprites.png)
 *  2. Full-head character sprite (4x2 sheet: row 0 = phone x2, typing x2)
 *  3. High-back ergonomic chair foreground overlay (office-chair-back.png)
 *  4. Official engine SVG logo mounted onto the chair backrest at (249, 324)
 *  5. Monitor dynamic FX, status LED, phone cyan glow, and leader flag
 */
export function WorkstationCubicle({ agentId, state, engineId, leader, away }: {
  agentId?: string;
  state: Supervision;
  engineId?: string;
  leader?: boolean;
  away?: boolean;
}) {
  const id = useId();
  const clip = id + "-clip";
  const sweep = id + "-sweep";
  const avatar = useAgentAvatar(agentId, leader);
  const pose = state === "offline" || away ? "empty" : state === "working" ? "typing" : "phone";
  const signal = state === "attention" || state === "review" || state === "danger" ? state : undefined;

  const sceneVars = {
    "--cubicle-sheet": `url("${cubicleSprites}")`,
    "--chair-back-img": `url("${chairBackSprite}")`,
    "--avatar-sheet": `url("${avatar.sprite}")`,
  } as CSSProperties;

  return <span className="cubicle-scene" data-pose={pose} data-supervision={state}
    style={sceneVars} aria-hidden="true">
    {/* Layer 1: empty cubicle desk, monitor, partition, chair seat & base */}
    <span className="cubicle-sprite" />

    {/* Layer 2: selectable full-head character seated in chair (2-frame phone / 2-frame typing) */}
    {pose !== "empty" && <span className="cubicle-avatar-pose" data-pose={pose} />}

    {/* Layer 3: ergonomic high-back chair foreground shell (1:1 aligned to 768x512) */}
    <span className="cubicle-chair-back" />

    {/* Layer 4: official engine SVG logo emblazoned on the chair backrest */}
    <span className="cubicle-chair-logo">
      <ChairLogo engineId={engineId} />
    </span>

    {/* Layer 5: exact 768x512 overlay for monitor FX, status LED, and leader flag */}
    <svg className="cubicle-art cubicle-fx-svg" viewBox="0 0 768 512"
      preserveAspectRatio="xMidYMid meet" aria-hidden="true">
      <defs>
        <clipPath id={clip}>
          <polygon points="505,116 621,159 621,245 505,199" />
        </clipPath>
        <linearGradient id={sweep} x1="0%" y1="0%" x2="100%" y2="0%">
          <stop offset="0%" stopColor="var(--agent-signal)" stopOpacity="0" />
          <stop offset="50%" stopColor="var(--agent-signal)" stopOpacity=".52" />
          <stop offset="100%" stopColor="var(--agent-signal)" stopOpacity="0" />
        </linearGradient>
      </defs>

      {/* Subtle screen light bounce on desk surface */}
      {state !== "offline" && <polygon className="cubicle-desk-glow"
        points="426,220 554,268 486,312 362,258" />}

      {/* Inner monitor screen dynamic FX matching (505,116)-(621,159)-(621,245)-(505,199) */}
      {state !== "offline" && <g className="cubicle-screen-layer" clipPath={`url(#${clip})`}>
        <polygon className="cubicle-screen-tint" points="505,116 621,159 621,245 505,199" />
        {state === "working" && <>
          <g className="cubicle-code-lines" strokeLinecap="round">
            <path d="M518 140 L578 162" />
            <path d="M518 158 L602 189" />
            <path d="M518 176 L568 194" />
            <path d="M518 194 L594 222" />
          </g>
          <rect className="cubicle-code-sweep" x="450" y="105" width="76" height="150" fill={`url(#${sweep})`} />
        </>}
        {state === "idle" && <g className="cubicle-idle-prompt" strokeLinecap="round" fill="none">
          <path d="M522 162 l12 9 -12 5" />
          <path className="office-cursor" d="M542 178 l14 5" />
        </g>}
        {signal && <path className="cubicle-screen-symbol"
          d={signal === "review" ? "M544 176 L558 194 L588 164" : "M563 156 V186 M563 198 V201"} />}
      </g>}

      {/* Monitor corner status LED */}
      <circle className="monitor-led-halo" cx="614" cy="238" r="10" />
      <circle className="monitor-led" cx="614" cy="238" r="5" />

      {/* Leader flag mounted prominently on the right corner of the partition (clear of desk-bubble) */}
      <g transform="translate(658 146) scale(1.55)">
        <rect data-cubicle-flag-anchor="" x="-12" y="-36" width="52" height="52" fill="transparent" />
        {leader && <g data-leader-badge="">
          <path className="office-flag-base" d="m-10 0 10-5 12 5-11 6Z" />
          <path className="office-flag-pole" d="M1 1v-44" strokeWidth="3.2" />
          <path className="office-flag-cloth" d="M2.5-40 16-44l13 6 14-2v22l-14 2-13-6-13.5 3.6Z" />
          <path className="office-flag-fold" d="m16-44 13 6v22l-13-6Z" />
        </g>}
      </g>
    </svg>

    {/* Cyan screen flicker when idle employee is browsing phone */}
    {pose === "phone" && <span className="cubicle-phone-glow" />}
  </span>;
}
