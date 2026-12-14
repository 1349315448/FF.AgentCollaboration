import { useSyncExternalStore } from "react";

const media = typeof window==="undefined" ? undefined : window.matchMedia("(width < 768px)");
const compactMedia = typeof window==="undefined" ? undefined : window.matchMedia("(width < 900px)");
function subscribe(change:()=>void) {
  media?.addEventListener("change",change);
  return ()=>media?.removeEventListener("change",change);
}
function subscribeCompact(change:()=>void) {
  compactMedia?.addEventListener("change",change);
  return ()=>compactMedia?.removeEventListener("change",change);
}
export function useMobileViewport() {
  return useSyncExternalStore(subscribe,()=>media?.matches===true,()=>false);
}
export function useCompactViewport() {
  return useSyncExternalStore(subscribeCompact,()=>compactMedia?.matches===true,()=>false);
}
