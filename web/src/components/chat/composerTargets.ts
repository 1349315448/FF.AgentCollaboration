import type { ChatTarget } from "./chatModel";
import type { Marker } from "./chatDraft";

export function mentionQuery(text:string,cursor:number) {
  const match=text.slice(0,cursor).match(/(?:^|[^A-Za-z0-9._+@#-])([@#])([^\s@#，。！？、；：]*)$/);
  return match&&{marker:match[1] as Marker,term:match[2],start:cursor-match[2].length-1};
}

export function composerTargets(targets:ChatTarget[],recipients:ChatTarget[],recentKeys:string[],
    pickerMarker:Marker|null,match:ReturnType<typeof mentionQuery>,requiresAgent:boolean) {
  const human = recipients.find(choice=>choice.kind==="human");
  const search=match?.marker===pickerMarker?match.term.toLocaleLowerCase():"";
  const listed=new Set<string>();
  const matches = pickerMarker===null ? [] : targets.filter(choice=>{
    if (pickerMarker!=="#" && (choice.referenceOnly || human || recipients.length&&choice.kind==="human" || requiresAgent&&choice.kind==="human" || listed.has(choice.key))) return false;
    if (![choice.name,choice.engine,choice.detail,choice.project,choice.groupName].join(" ").toLocaleLowerCase().includes(search)) return false;
    listed.add(choice.key);
    return true;
  });
  const recentTargets = recentKeys
    .map(key=>targets.find(t=>t.key===key && !t.referenceOnly && (!human && !(recipients.length && t.kind==="human"))))
    .filter((t):t is ChatTarget=>!!t && !recipients.some(r=>r.key===t.key))
    .slice(0,3);

  return {human,search,matches,recentTargets};
}
