import type { Snapshot } from "./workbenchStore";

// 快照来自 JSON。按完整字段比较，新字段默认触发刷新，不维护会漏掉权限变更的白名单。
function equal(a:unknown,b:unknown):boolean{
  if(a===b)return true;
  if(!a||!b||typeof a!=="object"||typeof b!=="object"||Array.isArray(a)!==Array.isArray(b))return false;
  const left=a as Record<string,unknown>,right=b as Record<string,unknown>;
  const keys=Object.keys(left);
  return keys.length===Object.keys(right).length && keys.every(k=>Object.hasOwn(right,k)&&equal(left[k],right[k]));
}

// 仅合并显示时间已由 useWorkDuration 的本地秒表覆盖的增量。暂停、倒退、校时和换轮立即发布。
export function redundantClockFrame(previous:Snapshot|undefined,next:Snapshot,now=Date.now()){
  if(!previous || previous.windows.length!==next.windows.length)return false;
  const {windows:before,...prior}=previous;
  const {windows:after,...current}=next;
  let tick=false;
  for(let i=0;i<after.length;i++){
    const a=before[i],b=after[i];
    if(a.workingMs===b.workingMs){
      if(!equal(a,b))return false;
      continue;
    }
    const {workingMs:start,...oldWindow}=a;
    const {workingMs:end,...newWindow}=b;
    const since=Date.parse(b.workingSince??"");
    if(!Number.isFinite(since)||typeof start!=="number"||typeof end!=="number"||
        end<start || end>now-since || !equal(oldWindow,newWindow))return false;
    tick=true;
  }
  return tick && equal(prior,current);
}
