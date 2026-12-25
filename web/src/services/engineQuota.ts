import {useSyncExternalStore} from "react";
import {quotaPresentation} from "../runtime/quotaWindows.js";

interface QuotaEntry {quota:unknown; loading:boolean; error:string|undefined}
const entries=new Map<string,QuotaEntry>();
const listeners=new Set<()=>void>();
function subscribe(listener:()=>void) {listeners.add(listener);return ()=>{listeners.delete(listener);};}
export function quotaKey(engine:string,project?:string|null) {
  return engine==="dsh" && project ? engine+"|"+project : engine;
}
export function isLowQuota(value?:string) {
  if (!value) return false;
  for (const match of value.matchAll(/(\d+(?:\.\d+)?)%/g)) {
    if (Number(match[1])<=20) return true;
  }
  return false;
}
export function useEngineQuota(engine:string,project?:string|null,model?:string|null) {
  const entry=useSyncExternalStore(subscribe,()=>entries.get(quotaKey(engine,project)));
  return entry && {...quotaPresentation(entry,engine,model),loading:entry.loading};
}
export function publishEngineQuota(key:string,entry:QuotaEntry) {
  const old=entries.get(key);
  if (old && old.quota===entry.quota && old.error===entry.error && old.loading===entry.loading) return;
  entries.set(key,entry);
  listeners.forEach(listener=>listener());
}
