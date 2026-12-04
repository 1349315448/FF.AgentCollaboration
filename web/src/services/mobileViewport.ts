import { useSyncExternalStore } from "react";

const media = typeof window==="undefined" ? undefined : window.matchMedia("(width < 768px)");
function subscribe(change:()=>void) {
  media?.addEventListener("change",change);
  return ()=>media?.removeEventListener("change",change);
}
export function useMobileViewport() {
  return useSyncExternalStore(subscribe,()=>media?.matches===true,()=>false);
}
