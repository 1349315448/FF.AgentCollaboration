import { useSyncExternalStore } from "react";

export type OfficeStyle = "chibi" | "minimal";

const STORAGE_KEY = "ff.office.style.v1";

function loadStyle(): OfficeStyle {
  try {
    const saved = localStorage.getItem(STORAGE_KEY);
    return saved === "minimal" ? "minimal" : "chibi";
  } catch {
    return "chibi";
  }
}

let currentStyle: OfficeStyle = loadStyle();
const listeners = new Set<() => void>();

export function officeStylePreference(): OfficeStyle {
  return currentStyle;
}

export function setOfficeStylePreference(style: OfficeStyle) {
  const next: OfficeStyle = style === "minimal" ? "minimal" : "chibi";
  if (next === currentStyle) return;
  currentStyle = next;
  try {
    localStorage.setItem(STORAGE_KEY, next);
  } catch {
    // Ignore storage quota / privacy mode errors
  }
  listeners.forEach(fn => fn());
}

export function subscribeOfficeStyle(listener: () => void) {
  listeners.add(listener);
  return () => { listeners.delete(listener); };
}

export function useOfficeStyle(): OfficeStyle {
  return useSyncExternalStore(subscribeOfficeStyle, officeStylePreference, officeStylePreference);
}
