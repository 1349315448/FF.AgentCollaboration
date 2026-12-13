import { useSyncExternalStore } from "react";
import leadMaleSheet from "../assets/sprites/avatar-lead-male.webp";
import leadFemaleSheet from "../assets/sprites/avatar-lead-female.webp";
import devMaleSheet from "../assets/sprites/avatar-dev-male.webp";
import devFemaleSheet from "../assets/sprites/avatar-dev-female.webp";
import casualMaleSheet from "../assets/sprites/avatar-casual-male.webp";
import designFemaleSheet from "../assets/sprites/avatar-design-female.webp";
import leadMaleCubicle from "../assets/sprites/cubicle-lead-male.webp";
import leadFemaleCubicle from "../assets/sprites/cubicle-lead-female.webp";
import devMaleCubicle from "../assets/sprites/cubicle-dev-male.webp";
import devFemaleCubicle from "../assets/sprites/cubicle-dev-female.webp";
import casualMaleCubicle from "../assets/sprites/cubicle-casual-male.webp";
import designFemaleCubicle from "../assets/sprites/cubicle-design-female.webp";

export type AvatarId =
  | "lead-male"
  | "lead-female"
  | "dev-male"
  | "dev-female"
  | "casual-male"
  | "design-female";

export interface AgentAvatarOption {
  id: AvatarId;
  label: string;
  gender: "男" | "女";
  tag: string;
  accent: string;
  sprite: string;
  cubicleSprite: string;
}

export const AGENT_AVATARS: readonly AgentAvatarOption[] = [
  { id: "lead-male", label: "精英男", gender: "男", tag: "西装眼镜", accent: "#1e3a8a", sprite: leadMaleSheet, cubicleSprite: leadMaleCubicle },
  { id: "lead-female", label: "干练女", gender: "女", tag: "米白西装", accent: "#be185d", sprite: leadFemaleSheet, cubicleSprite: leadFemaleCubicle },
  { id: "dev-male", label: "研发男", gender: "男", tag: "休闲西装", accent: "#0f766e", sprite: devMaleSheet, cubicleSprite: devMaleCubicle },
  { id: "dev-female", label: "研发女", gender: "女", tag: "马尾衬衫", accent: "#0369a1", sprite: devFemaleSheet, cubicleSprite: devFemaleCubicle },
  { id: "casual-male", label: "极客男", gender: "男", tag: "针织开衫", accent: "#15803d", sprite: casualMaleSheet, cubicleSprite: casualMaleCubicle },
  { id: "design-female", label: "设计女", gender: "女", tag: "丸子头", accent: "#b45309", sprite: designFemaleSheet, cubicleSprite: designFemaleCubicle },
] as const;

const AVATAR_MAP = new Map<AvatarId, AgentAvatarOption>(AGENT_AVATARS.map(a => [a.id, a]));
const LEAD_POOL: readonly AvatarId[] = ["lead-male", "lead-female"];
const STAFF_POOL: readonly AvatarId[] = ["dev-male", "dev-female", "casual-male", "design-female"];
const STORAGE_KEY = "ff.agent.avatars.v1";

function hashString(input: string): number {
  let h = 2166136261;
  for (let i = 0; i < input.length; i++) {
    h ^= input.charCodeAt(i);
    h = Math.imul(h, 16777619);
  }
  return h >>> 0;
}

function loadOverrides(): Record<string, AvatarId> {
  try {
    const raw = localStorage.getItem(STORAGE_KEY);
    if (!raw) return {};
    const parsed = JSON.parse(raw) as Record<string, unknown>;
    const clean: Record<string, AvatarId> = {};
    for (const [k, v] of Object.entries(parsed)) {
      if (typeof v === "string" && AVATAR_MAP.has(v as AvatarId)) {
        clean[k] = v as AvatarId;
      }
    }
    return clean;
  } catch {
    return {};
  }
}

let overrides: Record<string, AvatarId> = loadOverrides();
const listeners = new Set<() => void>();

function notify() {
  listeners.forEach(fn => fn());
}

function persist() {
  try {
    localStorage.setItem(STORAGE_KEY, JSON.stringify(overrides));
  } catch {
    // Ignore storage quota / privacy mode errors
  }
}

export function getStoredAvatar(agentId?: string): AvatarId | "" {
  if (!agentId) return "";
  return overrides[agentId] ?? "";
}

export function resolveAgentAvatar(agentId?: string, isLeader?: boolean): AgentAvatarOption {
  const custom = agentId ? overrides[agentId] : undefined;
  if (custom) {
    const found = AVATAR_MAP.get(custom);
    if (found) return found;
  }
  const pool = isLeader ? LEAD_POOL : STAFF_POOL;
  const idx = agentId ? hashString(agentId) % pool.length : 0;
  return AVATAR_MAP.get(pool[idx])!;
}

export function setAgentAvatar(agentId: string, avatarId: AvatarId | "") {
  if (!agentId) return;
  const next = { ...overrides };
  if (!avatarId) {
    delete next[agentId];
  } else if (AVATAR_MAP.has(avatarId)) {
    next[agentId] = avatarId;
  } else {
    return;
  }
  overrides = next;
  persist();
  notify();
}

function subscribe(listener: () => void) {
  listeners.add(listener);
  return () => { listeners.delete(listener); };
}

function getSnapshot() {
  return overrides;
}

export function useAgentAvatar(agentId?: string, isLeader?: boolean): AgentAvatarOption {
  useSyncExternalStore(subscribe, getSnapshot);
  return resolveAgentAvatar(agentId, isLeader);
}

export function useStoredAvatar(agentId?: string): AvatarId | "" {
  const map = useSyncExternalStore(subscribe, getSnapshot);
  return agentId ? map[agentId] ?? "" : "";
}
