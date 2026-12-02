import { useEffect, useState } from "react";

export const LONG_WORK_MS = 10 * 60 * 1000;

export function formatWorkDuration(ms: number): string {
  const totalSeconds = Math.max(0, Math.floor(ms / 1000));
  const hours = Math.floor(totalSeconds / 3600);
  const minutes = Math.floor((totalSeconds % 3600) / 60);
  const seconds = totalSeconds % 60;
  const pad = (n: number) => String(n).padStart(2, "0");
  return hours > 0 ? `${hours}:${pad(minutes)}:${pad(seconds)}` : `${pad(minutes)}:${pad(seconds)}`;
}

export interface WorkDurationDisplay {
  text: string;
  long: boolean;
  paused: boolean;
}

const listeners = new Set<() => void>();
let timer: ReturnType<typeof setInterval> | null = null;

function subscribeTick(listener: () => void) {
  listeners.add(listener);
  if (timer == null) {
    timer = setInterval(() => {
      listeners.forEach(fn => fn());
    }, 1000);
  }
  return () => {
    listeners.delete(listener);
    if (listeners.size === 0 && timer != null) {
      clearInterval(timer);
      timer = null;
    }
  };
}

export function computeWorkDuration(
  workingMs?: number | null,
  workingSince?: string | null,
  nowMs: number = Date.now(),
): WorkDurationDisplay | null {
  if (workingSince) {
    const started = Date.parse(workingSince);
    const liveMs = Number.isFinite(started) ? Math.max(0, nowMs - started) : Math.max(0, workingMs ?? 0);
    const elapsed = Math.max(workingMs ?? 0, liveMs);
    return { text: formatWorkDuration(elapsed), long: elapsed >= LONG_WORK_MS, paused: false };
  }
  if (typeof workingMs === "number" && workingMs > 0) {
    return { text: formatWorkDuration(workingMs), long: workingMs >= LONG_WORK_MS, paused: true };
  }
  return null;
}

export function useWorkDuration(workingMs?: number | null, workingSince?: string | null): WorkDurationDisplay | null {
  const [now, setNow] = useState(() => Date.now());
  const active = Boolean(workingSince);
  useEffect(() => {
    if (!active) return;
    setNow(Date.now());
    return subscribeTick(() => setNow(Date.now()));
  }, [active, workingSince]);
  return computeWorkDuration(workingMs, workingSince, now);
}
