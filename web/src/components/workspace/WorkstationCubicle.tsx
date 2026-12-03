import { useId, type CSSProperties } from "react";
import cubicleSprites from "../../assets/sprites/office-cubicle-sprites.png";
import { useAgentAvatar } from "../../services/agentAvatars";
import { engineLogoSvg } from "../../services/engineLogos";
import type { OfficeStyle } from "../../services/officeStyle";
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
 * Pure-SVG minimalist isometric cubicle (pre-silhouette original style).
 * Leader flag is mounted on the front-right desk corner so it is never hidden by the top desk bubble.
 */
function MinimalSvgCubicle({ state, leader, away }: {
  state: Supervision;
  leader?: boolean;
  away?: boolean;
}) {
  const id = useId();
  const reflection = id + "-reflection";
  const sweep = id + "-sweep";
  const codeClip = id + "-code";
  const signal = state === "attention" || state === "review" || state === "danger" ? state : undefined;

  return <span className="cubicle-scene cubicle-scene--minimal" data-supervision={state} aria-hidden="true">
    <svg className="cubicle-art" viewBox="0 0 228 134" preserveAspectRatio="xMidYMid meet" aria-hidden="true">
      <defs>
        <radialGradient id={reflection}>
          <stop stopColor="var(--agent-signal)" stopOpacity=".42" />
          <stop offset="1" stopColor="var(--agent-signal)" stopOpacity="0" />
        </radialGradient>
        <linearGradient id={sweep}>
          <stop stopColor="var(--accent)" stopOpacity="0" />
          <stop offset=".5" stopColor="var(--accent)" stopOpacity=".95" />
          <stop offset="1" stopColor="var(--accent)" stopOpacity="0" />
        </linearGradient>
        <clipPath id={codeClip}>
          <rect x="4" y="3" width="19" height="1.6" rx=".8" />
          <rect x="4" y="6.4" width="13.5" height="1.6" rx=".8" />
          <rect x="4" y="9.8" width="16.5" height="1.6" rx=".8" />
        </clipPath>
      </defs>

      <g>
        <polygon className="office-floor-shadow" points="114,53 192,90 118,128 40,90" />
        <polygon className="office-pad-top" points="114,50 186,86 118,120 46,84" />
        <polygon className="office-pad-left" points="46,84 118,120 118,124 46,88" />
        <polygon className="office-pad-right" points="118,120 186,86 186,90 118,124" />
        <polygon className="office-wall-left" points="114,50 50,82 50,54 114,22" />
        <polygon className="office-wall-right" points="114,50 182,84 182,56 114,22" />
        <polygon className="office-wall-edge-l" points="46,52 50,54 50,82 46,80" />
        <polygon className="office-wall-edge-r" points="186,54 182,56 182,84 186,82" />
        <polygon className="office-wall-cap" points="114,18 46,52 50,54 114,22 182,56 186,54" />
        <polygon className="office-object-shadow" points="95,69 147,95 170,83 118,57" />
        <path className="office-metal-line" d="M97 56v17m2-16v16" />
        <g className="office-drawer">
          <polygon className="office-drawer-front" points="130,72 146,80 146,94 130,86" />
          <polygon className="office-drawer-side" points="146,80 164,71 164,85 146,94" />
          <path className="office-detail-line" d="M131 77.5 145 84.5M131 82.5 145 89.5m-9-11.2 4 2m-4 3 4 2m-4 3 4 2" />
        </g>
        <polygon className="office-desk-panel" points="94,54 146,80 146,83.5 94,57.5" />
        <polygon className="office-desk-side" points="146,80 170,68 170,71.5 146,83.5" />
        <polygon className="office-desk-top" points="118,42 170,68 146,80 94,54" />
        <ellipse className="cubicle-desk-reflection" cx="0" cy="0" rx="22" ry="9"
          transform="translate(128 63) rotate(26.5)" fill={`url(#${reflection})`} />
        <polygon className="office-keyboard" points="118,56 138,66 132,69 112,59" />
        <path className="office-detail-line" d="M116 58.6 133 67.1" />
        <polygon className="office-monitor-base" points="136,56 144,60 138,63 130,59" />
        <path className="office-monitor-neck" d="M137 59v-8" />
        <g className="desk-monitor">
          <polygon className="office-monitor-case" points="120,26 123,24.5 155,40.5 155,58.5 152,60 120,44" />
          <polygon className="office-monitor-bezel" points="120,26 152,42 152,60 120,44" />
          <polygon className="desk-screen" points="122,29 150,43 150,57 122,43" />
          <circle className="monitor-led-halo" cx="149.2" cy="56.5" r="3.4" />
          <circle className="monitor-led" cx="149.2" cy="56.5" r="1.5" />
        </g>
        <g className="office-chair" data-away={(state === "offline" || away) || undefined} transform="translate(100 84)">
          <g className="office-chair-position">
            <ellipse className="office-object-shadow" cx="0" cy="9" rx="13" ry="7" />
            <path className="office-metal-line" d="M0 7v-8m0 8-10 4m10-4 9 4.5M0 7l-9-3.5M0 7l9-3.5" />
            <polygon className="office-chair-seat" data-chair-anchor="" points="0,-6 12,0 1,6 -11,0" />
            <polygon className="office-chair-frame" points="-11,0 1,6 1,8.5 -11,2.5" />
            <polygon className="office-chair-frame" points="1,6 12,0 12,2.5 1,8.5" />
            <path className="office-chair-frame" d="M-11 -1 L-11 -14 Q-6 -16 0 -13 L0 0 Q-6 2 -11 -1 Z" />
            <path className="office-chair-mesh" d="M-9.5 -2.2 L-9.5 -12.4 Q-5.5 -13.8 -1.5 -11.5 L-1.5 -1.4 Q-5.5 .2 -9.5 -2.2 Z" />
            <path className="office-metal-line" d="M-10 -4.5h4.5m3.5 5.5 4-2" />
          </g>
        </g>
      </g>

      <g transform="matrix(1 0.5 0 1 122 29)">
        {state === "idle" && <>
          <path className="office-prompt" d="m4 5 3 2.1-3 2.1m5 .3h4.2" />
          <path className="office-prompt office-cursor" d="M14.5 9.6V5.4" />
        </>}
        {state === "working" && <g clipPath={`url(#${codeClip})`}>
          <rect className="office-code" x="3" y="2" width="22" height="10.5" />
          <rect className="office-code-sweep" x="-10" y="2" width="12" height="10.5" fill={`url(#${sweep})`} />
        </g>}
        {signal && <path className="office-screen-symbol"
          d={signal === "review" ? "m10.5 7.4 2.5 2.5 5-5.2" : "M14 4.2v4m0 2.1v.2"} />}
      </g>

      {/* Leader flag mounted on the front-right desk surface (clear of top desk-bubble) */}
      <g transform="translate(156 71)">
        <rect data-cubicle-flag-anchor="" x="-5" y="-20" width="24" height="25" fill="transparent" />
        {leader && <g data-leader-badge="">
          <path className="office-flag-base" d="m-4 0 4-2 5 2-4.5 2.5Z" />
          <path className="office-flag-pole" d="M0.5 0.5v-18" />
          <path className="office-flag-cloth" d="M1.2-16.5 7-18l5 2.5 5.5-.8v8.8l-5.5.8-5-2.5-5.8 1.5Z" />
          <path className="office-flag-fold" d="m7-18 5 2.5v8.8l-5-2.5Z" />
        </g>}
      </g>
    </svg>
  </span>;
}

/**
 * Dual-mode workstation cubicle:
 * - "minimal": recovered pure-SVG isometric cubicle (crisp geometric vectors, zero sprites)
 * - "chibi" (Plan A): integrated desk+chair+seated-body sprite (office-cubicle-sprites.png, 2x2)
 *   so hands rest flush on the keyboard and posture matches the chair 100%, topped with a
 *   swappable Q-version character head anchored directly onto the collar.
 */
export function WorkstationCubicle({ agentId, state, engineId, leader, away, styleMode = "chibi" }: {
  agentId?: string;
  state: Supervision;
  engineId?: string;
  leader?: boolean;
  away?: boolean;
  styleMode?: OfficeStyle;
}) {
  const id = useId();
  const clip = id + "-clip";
  const sweep = id + "-sweep";
  const avatar = useAgentAvatar(agentId, leader);

  if (styleMode === "minimal") {
    return <MinimalSvgCubicle state={state} leader={leader} away={away} />;
  }

  const pose = state === "offline" || away ? "empty" : state === "working" || state === "danger" ? "typing" : "phone";
  const signal = state === "attention" || state === "review" || state === "danger" ? state : undefined;

  const sceneVars = {
    "--cubicle-sheet": `url("${cubicleSprites}")`,
    "--cubicle-role-sheet": `url("${avatar.cubicleSprite}")`,
  } as CSSProperties;

  return <span className="cubicle-scene" data-pose={pose} data-supervision={state}
    style={sceneVars} aria-hidden="true">
    {/* Layer 1: full integrated desk + chair + character sprite (empty base or 3x1 role sheet) */}
    <span className="cubicle-sprite" data-pose={pose} />

    {/* Anchor for reception secretary & peer agent walking visits */}
    <span className="cubicle-chair-anchor" data-chair-anchor="" aria-hidden="true" />

    {/* Layer 2: official engine SVG logo emblazoned on the chair backrest */}
    <span className="cubicle-chair-logo">
      <ChairLogo engineId={engineId} />
    </span>

    {/* Layer 4: exact 768x512 overlay for monitor FX, status LED, and desk-mounted leader flag */}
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

      {/* Inner monitor screen dynamic FX matching (505,116)-(621,159)-(621,245)-(505,199) */}
      {state !== "offline" && <g className="cubicle-screen-layer" clipPath={`url(#${clip})`}>
        <polygon className="cubicle-screen-tint" points="505,116 621,159 621,245 505,199" />
        {pose === "typing" && <>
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

      {/* Leader flag mounted on the front-right corner of the desk (never covered by top desk-bubble) */}
      <g transform="translate(612 302) scale(1.42)">
        <rect data-cubicle-flag-anchor="" x="-12" y="-36" width="52" height="52" fill="transparent" />
        {leader && <g data-leader-badge="">
          <path className="office-flag-base" d="m-10 0 10-5 12 5-11 6Z" />
          <path className="office-flag-pole" d="M1 1v-44" strokeWidth="3.2" />
          <path className="office-flag-cloth" d="M2.5-40 16-44l13 6 14-2v22l-14 2-13-6-13.5 3.6Z" />
          <path className="office-flag-fold" d="m16-44 13 6v22l-13-6Z" />
        </g>}
      </g>
    </svg>

    {/* Cyan screen flicker anchored directly onto the held smartphone in cell (1,0) */}
    {pose === "phone" && <span className="cubicle-phone-glow" />}
  </span>;
}
