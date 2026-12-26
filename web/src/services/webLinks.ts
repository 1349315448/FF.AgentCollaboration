export function webHref(value:string):string|undefined {
  if (!/^https?:\/\/[^/]/i.test(value) || /[\\\s\x00-\x1f\x7f]/.test(value)) return;
  try {
    const url=new URL(value);
    if (!url.username && !url.password) return url.href;
  } catch { /* Leave invalid URLs as plain text. */ }
}

interface WebLink {start:number; text:string; href:string; label?:string}

// Keep original source spans for mention offsets and report blocks, even with a shorter link label.
export function findWebLinks(text:string):WebLink[] {
  const links:WebLink[]=[];
  const start=/\[([^\[\]\r\n]+)\]\((?=https?:\/\/|\/api\/)|https?:\/\/|(?<![\w/])\/api\/(?=workspace\/file\?|topics\/[\w-]+\/chat\/[\w-]+\/attachments\/)/gi;
  for(let match; (match=start.exec(text));) {
    const label=match[1];
    const from=label ? start.lastIndex : match.index;
    let end=from, depth=0, brackets=0;
    for(;end<text.length;end++) {
      const c=text[end];
      if (/[\s<>"\x60]/.test(c) || (!label && /['«»“”，。！？；、（）【】]/.test(c))) break;
      if (c==="(") depth++;
      if (c===")" && depth--===0) break;
      if (c==="[") brackets++;
      if (c==="]" && brackets--===0) break;
    }
    if (label && text[end]!==")") continue;
    const raw=text.slice(from,end);
    const value=label ? raw : raw.replace(/[.,!;:]+$/,"");
    const href=/^\/api\/(?:workspace\/file\?|topics\/[\w-]+\/chat\/[\w-]+\/attachments\/)/.test(value)
      ?value:webHref(value);
    start.lastIndex=end+(label?1:0);
    if (href) links.push({start:match.index,text:label?text.slice(match.index,end+1):value,href,label});
  }
  return links;
}
