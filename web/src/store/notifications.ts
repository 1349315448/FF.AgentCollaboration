export interface GlobalNotice {
  id:string;
  kind:"approval"|"interrupt"|"reply"|"completed"|"info"|"success"|"warning"|"error";
  title:string;
  subtitle?:string;
  listSubtitle?:string;
  sender?:string;
  actionLabel?:string;
  topicId?:string;
  messageId?:string;
  createdAt?:string;
  sticky?:boolean;
  muted?:boolean;
  durationMs?:number;
  onAction?:()=>void|Promise<void>;
}

const mutedKey="ff.island.muted";
function readMuted():Set<string>{
  try{
    const ids=JSON.parse(localStorage.getItem(mutedKey)??"[]");
    return new Set(Array.isArray(ids)?ids:[]);
  }catch{return new Set();}
}

const queue=new Map<string,{source?:string;item:GlobalNotice}>();
const listeners=new Set<()=>void>();
let muted=readMuted();
let notices:GlobalNotice[]=[];
function publish(){
  notices=Array.from(queue.values(),row=>row.item).filter(item=>!item.muted && !muted.has(item.id));
  listeners.forEach(listener=>listener());
}
export const currentNotices=()=>notices;
export const inIsland=(item:GlobalNotice)=>!!(item.sticky || item.onAction);
export const currentToast=()=>notices.find(item=>!inIsland(item));
export function subscribeNotices(listener:()=>void){
  listeners.add(listener);
  return ()=>{listeners.delete(listener);};
}
export function pushNotice(item:GlobalNotice){
  queue.set(item.id,{item});
  publish();
}
export function dismissNotice(id:string){
  if(queue.delete(id))publish();
}
// Scoped events stay in the snapshot so a later refresh cannot replay an expired flash.
export function finishFlash(ids:string[]){
  let changed=false;
  for(const id of ids){
    const row=queue.get(id);
    if(row && row.source===undefined && !row.item.sticky){
      queue.delete(id);changed=true;
    }
  }
  if(changed)publish();
}
export function muteNotice(id:string){
  muteNotices([id]);
}
export function muteNotices(ids:string[]){
  for(const id of ids)muted.add(id);
  try{localStorage.setItem(mutedKey,JSON.stringify([...muted]));}catch{/* Keep the page-local selection. */}
  publish();
}
// IDs are global. A refresh may replace only its own source.
export function syncScopedNotices(source:string,items:GlobalNotice[]){
  for(const [id,row] of queue)if(row.source===source)queue.delete(id);
  for(const item of items)if(!queue.has(item.id))queue.set(item.id,{source,item});
  publish();
}
if(typeof window!=="undefined")window.addEventListener("storage",event=>{
  if(event.key===mutedKey || event.key===null){muted=readMuted();publish();}
});
