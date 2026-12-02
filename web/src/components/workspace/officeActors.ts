import { useSyncExternalStore } from "react";

export interface OfficePoint {
  x: number;
  y: number;
}

export interface ActiveActor {
  id: string;
  engineId?: string;
  label: string;
  x: number;
  y: number;
  walking: boolean;
  facingLeft: boolean;
  prop?: "task" | "report";
  speech?: string;
}

export interface OfficeActorsState {
  actors: ActiveActor[];
  awayIds: ReadonlySet<string>;
}

type Mission =
  | { kind: "dispatch"; targets: string[]; speech?: string }
  | { kind: "report"; source: string; speech?: string }
  | { kind: "peer"; source: string; engineId?: string; label: string; targets: string[]; speech?: string };

const media = typeof matchMedia === "function" ? matchMedia("(prefers-reduced-motion: reduce)") : null;
const SECRETARY_ID = "__secretary__";
const MAX_QUEUE = 4;

const actorsMap = new Map<string, ActiveActor>();
const awaySet = new Set<string>();
const queues = new Map<string, Mission[]>();
const running = new Set<string>();
const listeners = new Set<() => void>();
let generation = 0;
let cachedSnapshot: OfficeActorsState = { actors: [], awayIds: new Set() };

function emit() {
  cachedSnapshot = {
    actors: [...actorsMap.values()],
    awayIds: new Set(awaySet),
  };
  for (const listener of listeners) listener();
}

export function subscribeOfficeActors(listener: () => void) {
  listeners.add(listener);
  return () => { listeners.delete(listener); };
}

export function getOfficeActorsSnapshot(): OfficeActorsState {
  return cachedSnapshot;
}

export function useOfficeActors(): OfficeActorsState {
  return useSyncExternalStore(subscribeOfficeActors, getOfficeActorsSnapshot, getOfficeActorsSnapshot);
}

export function clearOfficeActors() {
  generation++;
  actorsMap.clear();
  awaySet.clear();
  queues.clear();
  running.clear();
  emit();
}

export function shortSpeech(text?: string, fallback?: string): string | undefined {
  if (!text) return fallback;
  const cleaned = text
    .replace(/^(@\S+\s*)+/g, "")
    .replace(/\s+/g, " ")
    .trim();
  if (!cleaned) return fallback;
  return cleaned.length > 11 ? cleaned.slice(0, 11) + "…" : cleaned;
}

function getRoom(): HTMLElement | null {
  return document.querySelector<HTMLElement>("#workstation-overview .office-room");
}

function roomPointOf(element: Element | null | undefined, room: HTMLElement): OfficePoint | undefined {
  if (!element || !element.getClientRects().length) return undefined;
  const rb = room.getBoundingClientRect();
  const eb = element.getBoundingClientRect();
  if (!rb.width || !room.offsetWidth) return undefined;
  const scale = rb.width / room.offsetWidth;
  return {
    x: (eb.left + eb.width / 2 - rb.left) / scale,
    y: (eb.top + eb.height / 2 - rb.top) / scale,
  };
}

function secretaryAnchor(room: HTMLElement): OfficePoint | undefined {
  const anchor = room.querySelector("[data-secretary-anchor]");
  return roomPointOf(anchor, room);
}

function deskChairPoint(room: HTMLElement, agentId: string): OfficePoint | undefined {
  const card = room.querySelector(`[data-workstation="${CSS.escape(agentId)}"]`);
  const anchor = card?.querySelector("[data-chair-anchor], .office-chair-seat") ?? card?.querySelector(".cubicle-scene");
  return roomPointOf(anchor, room);
}

function deskVisitPoint(room: HTMLElement, agentId: string): OfficePoint | undefined {
  const chair = deskChairPoint(room, agentId);
  // Stand neatly in the front-left aisle beside the cubicle's chair
  return chair ? { x: chair.x - 28, y: chair.y + 18 } : undefined;
}

function flashDesk(agentId: string) {
  const card = document.querySelector<HTMLElement>(`#workstation-overview [data-workstation="${CSS.escape(agentId)}"]`);
  if (!card) return;
  card.removeAttribute("data-actor-ping");
  void card.offsetWidth;
  card.setAttribute("data-actor-ping", "true");
  window.setTimeout(() => card.removeAttribute("data-actor-ping"), 700);
}

function flashReception() {
  const desk = document.querySelector<HTMLElement>("#workstation-overview [data-reception-desk]");
  if (!desk) return;
  desk.removeAttribute("data-actor-ping");
  void desk.offsetWidth;
  desk.setAttribute("data-actor-ping", "true");
  window.setTimeout(() => desk.removeAttribute("data-actor-ping"), 700);
}

/**
 * Build an isometric-friendly corridor path so characters walk along aisles
 * rather than cutting diagonally through cubicle partitions.
 */
function buildWalkWaypoints(from: OfficePoint, to: OfficePoint): OfficePoint[] {
  const dx = to.x - from.x;
  const dy = to.y - from.y;
  const dist = Math.hypot(dx, dy);
  if (dist < 48) return [from, to];

  // Pick a clean 2-segment isometric elbow leaning toward the front-left open corridor.
  // Isometric axes are roughly (2, 1) along rows and (-2, 1) across aisles.
  const elbowA: OfficePoint = { x: from.x + dx * 0.5, y: from.y + dy * 0.5 + Math.min(32, dist * 0.14) };
  // For longer vertical/horizontal trips, bend along the isometric aisle first.
  const isoMid: OfficePoint =
    Math.abs(dx) > Math.abs(dy) * 1.4
      ? { x: (from.x + to.x) * 0.5, y: Math.max(from.y, to.y) + 14 }
      : elbowA;
  return [from, isoMid, to];
}

function waitMs(ms: number, runGen: number): Promise<boolean> {
  return new Promise(resolve => {
    window.setTimeout(() => resolve(runGen === generation), ms);
  });
}

function animatePath(
  actorId: string,
  waypoints: OfficePoint[],
  speedPxPerSec: number,
  runGen: number
): Promise<boolean> {
  if (waypoints.length < 2) return Promise.resolve(runGen === generation);
  const segments: { from: OfficePoint; to: OfficePoint; len: number }[] = [];
  let totalLen = 0;
  for (let i = 0; i < waypoints.length - 1; i++) {
    const from = waypoints[i], to = waypoints[i + 1];
    const len = Math.hypot(to.x - from.x, to.y - from.y);
    if (len > 0.5) {
      segments.push({ from, to, len });
      totalLen += len;
    }
  }
  if (!segments.length) return Promise.resolve(runGen === generation);

  const duration = Math.max(420, Math.min(4800, (totalLen / speedPxPerSec) * 1000));
  const start = performance.now();

  return new Promise(resolve => {
    function step(now: number) {
      if (runGen !== generation) { resolve(false); return; }
      const actor = actorsMap.get(actorId);
      if (!actor) { resolve(false); return; }

      const rawT = Math.min(1, (now - start) / duration);
      // Smooth ease-in-out
      const t = rawT < 0.5 ? 2 * rawT * rawT : 1 - Math.pow(-2 * rawT + 2, 2) / 2;
      let targetDist = t * totalLen;
      let seg = segments[segments.length - 1];
      for (const candidate of segments) {
        if (targetDist <= candidate.len) { seg = candidate; break; }
        targetDist -= candidate.len;
      }
      const segT = seg.len > 0 ? Math.min(1, targetDist / seg.len) : 1;
      const nx = seg.from.x + (seg.to.x - seg.from.x) * segT;
      const ny = seg.from.y + (seg.to.y - seg.from.y) * segT;
      const facingLeft = seg.to.x < seg.from.x - 1 ? true : seg.to.x > seg.from.x + 1 ? false : actor.facingLeft;

      actorsMap.set(actorId, { ...actor, x: nx, y: ny, walking: rawT < 1, facingLeft });
      emit();

      if (rawT < 1) {
        requestAnimationFrame(step);
      } else {
        resolve(true);
      }
    }
    requestAnimationFrame(step);
  });
}

function updateActor(actorId: string, patch: Partial<ActiveActor>) {
  const current = actorsMap.get(actorId);
  if (!current) return;
  actorsMap.set(actorId, { ...current, ...patch });
  emit();
}

async function runSecretaryQueue(runGen: number) {
  if (running.has(SECRETARY_ID)) return;
  running.add(SECRETARY_ID);

  try {
    const queue = queues.get(SECRETARY_ID);
    while (queue && queue.length > 0 && runGen === generation) {
      const mission = queue.shift()!;
      const room = getRoom();
      if (!room) break;
      const home = secretaryAnchor(room);
      if (!home) break;

      const speed = queue.length >= 2 ? 145 : 105;
      awaySet.add(SECRETARY_ID);

      let currentPos = actorsMap.get(SECRETARY_ID)
        ? { x: actorsMap.get(SECRETARY_ID)!.x, y: actorsMap.get(SECRETARY_ID)!.y }
        : home;

      if (mission.kind === "dispatch") {
        actorsMap.set(SECRETARY_ID, {
          id: SECRETARY_ID, engineId: "secretary", label: "小秘书",
          x: currentPos.x, y: currentPos.y, walking: true, facingLeft: false,
          prop: "task",
        });
        emit();

        for (const targetId of mission.targets) {
          const liveRoom = getRoom();
          if (!liveRoom || runGen !== generation) break;
          const dest = deskVisitPoint(liveRoom, targetId);
          if (!dest) continue;

          const ok = await animatePath(SECRETARY_ID, buildWalkWaypoints(currentPos, dest), speed, runGen);
          if (!ok) break;
          currentPos = dest;

          updateActor(SECRETARY_ID, {
            walking: false,
            facingLeft: false,
            speech: mission.speech ?? "派发新任务",
          });
          flashDesk(targetId);
          if (!(await waitMs(850, runGen))) break;
          updateActor(SECRETARY_ID, { speech: undefined });
        }
      } else if (mission.kind === "report") {
        const dest = deskVisitPoint(room, mission.source);
        if (dest) {
          actorsMap.set(SECRETARY_ID, {
            id: SECRETARY_ID, engineId: "secretary", label: "小秘书",
            x: currentPos.x, y: currentPos.y, walking: true, facingLeft: false,
            prop: undefined,
          });
          emit();

          if (await animatePath(SECRETARY_ID, buildWalkWaypoints(currentPos, dest), speed, runGen)) {
            currentPos = dest;
            updateActor(SECRETARY_ID, { walking: false, facingLeft: false, prop: "report", speech: "取汇报中…" });
            flashDesk(mission.source);
            if (await waitMs(750, runGen)) {
              updateActor(SECRETARY_ID, { speech: undefined });
              const liveRoom = getRoom();
              const backHome = liveRoom ? secretaryAnchor(liveRoom) ?? home : home;
              if (await animatePath(SECRETARY_ID, buildWalkWaypoints(currentPos, backHome), speed, runGen)) {
                currentPos = backHome;
                // Hand off toward the left chat panel
                updateActor(SECRETARY_ID, {
                  walking: false,
                  facingLeft: true,
                  prop: "report",
                  speech: mission.speech ?? "已呈报群聊",
                });
                flashReception();
                await waitMs(900, runGen);
                updateActor(SECRETARY_ID, { speech: undefined, prop: undefined });
              }
            }
          }
        }
      }

      // If no more missions are queued, walk back to the reception desk and sit down.
      if (runGen === generation && queue.length === 0) {
        const liveRoom = getRoom();
        const backHome = liveRoom ? secretaryAnchor(liveRoom) ?? home : home;
        if (Math.hypot(backHome.x - currentPos.x, backHome.y - currentPos.y) > 8) {
          updateActor(SECRETARY_ID, { prop: undefined, speech: undefined, walking: true });
          await animatePath(SECRETARY_ID, buildWalkWaypoints(currentPos, backHome), speed, runGen);
        }
      }
    }
  } finally {
    running.delete(SECRETARY_ID);
    if (runGen === generation) {
      actorsMap.delete(SECRETARY_ID);
      awaySet.delete(SECRETARY_ID);
      emit();
    }
  }
}

async function runAgentQueue(agentId: string, runGen: number) {
  if (running.has(agentId)) return;
  running.add(agentId);

  try {
    const queue = queues.get(agentId);
    while (queue && queue.length > 0 && runGen === generation) {
      const mission = queue.shift()!;
      if (mission.kind !== "peer") continue;
      const room = getRoom();
      if (!room) break;
      const homeSeat = deskChairPoint(room, agentId);
      const homeAisle = deskVisitPoint(room, agentId);
      if (!homeSeat || !homeAisle) break;

      const speed = queue.length >= 2 ? 140 : 100;
      awaySet.add(agentId);

      let currentPos = actorsMap.get(agentId)
        ? { x: actorsMap.get(agentId)!.x, y: actorsMap.get(agentId)!.y }
        : homeSeat;

      actorsMap.set(agentId, {
        id: agentId,
        engineId: mission.engineId,
        label: mission.label,
        x: currentPos.x,
        y: currentPos.y,
        walking: true,
        facingLeft: true,
      });
      emit();

      // Step out of chair into aisle first if starting from seat
      if (Math.hypot(currentPos.x - homeSeat.x, currentPos.y - homeSeat.y) < 10) {
        if (!(await animatePath(agentId, [homeSeat, homeAisle], speed, runGen))) break;
        currentPos = homeAisle;
      }

      for (const targetId of mission.targets) {
        const liveRoom = getRoom();
        if (!liveRoom || runGen !== generation) break;
        const dest = deskVisitPoint(liveRoom, targetId);
        if (!dest) continue;

        const ok = await animatePath(agentId, buildWalkWaypoints(currentPos, dest), speed, runGen);
        if (!ok) break;
        currentPos = dest;

        updateActor(agentId, {
          walking: false,
          facingLeft: false,
          speech: mission.speech ?? "同步一下进度…",
        });
        flashDesk(targetId);
        if (!(await waitMs(1150, runGen))) break;
        updateActor(agentId, { speech: undefined });
      }

      // Return to own desk if queue is empty
      if (runGen === generation && queue.length === 0) {
        const liveRoom = getRoom();
        const backAisle = liveRoom ? deskVisitPoint(liveRoom, agentId) ?? homeAisle : homeAisle;
        const backSeat = liveRoom ? deskChairPoint(liveRoom, agentId) ?? homeSeat : homeSeat;
        if (await animatePath(agentId, buildWalkWaypoints(currentPos, backAisle), speed, runGen)) {
          await animatePath(agentId, [backAisle, backSeat], speed, runGen);
        }
      }
    }
  } finally {
    running.delete(agentId);
    if (runGen === generation) {
      actorsMap.delete(agentId);
      awaySet.delete(agentId);
      emit();
    }
  }
}

function pushMission(actorId: string, mission: Mission) {
  if (media?.matches || document.visibilityState !== "visible") return;
  const list = queues.get(actorId) ?? [];
  if (list.length >= MAX_QUEUE) list.shift();
  list.push(mission);
  queues.set(actorId, list);
  const runGen = generation;
  if (actorId === SECRETARY_ID) void runSecretaryQueue(runGen);
  else void runAgentQueue(actorId, runGen);
}

export function enqueueSecretaryDispatch(targets: string[], text?: string) {
  const unique = [...new Set(targets)];
  if (!unique.length) return;
  pushMission(SECRETARY_ID, {
    kind: "dispatch",
    targets: unique,
    speech: shortSpeech(text, "派发新任务"),
  });
}

export function enqueueSecretaryReport(source: string, text?: string) {
  if (!source) return;
  pushMission(SECRETARY_ID, {
    kind: "report",
    source,
    speech: shortSpeech(text, "已汇报给用户"),
  });
}

export function enqueueAgentPeerVisit(
  source: string,
  targets: string[],
  meta: { engineId?: string; label: string; text?: string }
) {
  const unique = [...new Set(targets.filter(id => id !== source))];
  if (!unique.length) return;
  pushMission(source, {
    kind: "peer",
    source,
    engineId: meta.engineId,
    label: meta.label,
    targets: unique,
    speech: shortSpeech(meta.text, "讨论一下…"),
  });
}

export const SECRETARY_ACTOR_ID = SECRETARY_ID;
