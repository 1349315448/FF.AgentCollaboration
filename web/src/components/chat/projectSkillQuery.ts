import type { ProjectSkill } from "../../services/projectSkills";

const commands=new Set("model effort reasoning approval reconnect balance usage thought trace session new fork rename status inbox native clear help exit quit".split(" "));

export function skillQuery(text:string,caret:number) {
  const hit=/(?:^|\s)\/([\p{L}\p{N}_-]*)$/u.exec(text.slice(0,caret));
  if (!hit || commands.has(hit[1].toLowerCase()) || /[^\s，。！？、；：]/u.test(text[caret]??"")) return null;
  return {start:caret-hit[1].length-1,end:caret,term:hit[1]};
}

export function skillMarks(text:string) {
  if (!text.includes("【项目技能：")) return [];
  return Array.from(text.matchAll(/【项目技能：([.\w-]+\/[\p{L}\p{N}_.-]+)】/gu),
    match=>({start:match.index,text:match[0],key:match[1]}));
}

export function matchingSkills(rows:ProjectSkill[], engines:string[], term:string) {
  const search=term.trim().toLowerCase();
  return rows.filter(row=>(!row.engines.length || engines.every(engine=>row.engines.includes(engine))) &&
    [row.name,row.origin,row.title].join(" ").toLowerCase().includes(search));
}
