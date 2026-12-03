export function projectMarkdownLink(url:string,project:string) {
  let path:string;
  try { path=decodeURIComponent(url); } catch { return undefined; }
  if (!path || /[\u0000-\u001f]/.test(path)) return undefined;
  const file=/^file:\/\/\//i.test(path);
  if (file) path=path.slice(7);
  else if (/^(?:[a-z][a-z\d+.-]*:(?![\\/])|[a-z][a-z\d+.-]*:\/\/|\/\/)/i.test(path)) return undefined;
  path=path.replace(/\\/g,"/").replace(/^\/(?=[a-z]:\/)/i,"");
  const suffix=/(?:#L?|:)([1-9]\d*)(?:-L?\d+)?$/i.exec(path);
  const line=suffix?Number(suffix[1]):undefined;
  if (suffix) path=path.slice(0,-suffix[0].length);
  if (/[?#]/.test(path)) return undefined;
  const absolute=/^(?:[a-z]:\/|\/)/i.test(path);
  const root=project.replace(/\\/g,"/").replace(/\/+$/,"")+"/";
  const fold=(value:string)=>/^[a-z]:\//i.test(root)?value.toLowerCase():value;
  if (absolute) {
    if (!fold(path).startsWith(fold(root))) return undefined;
    path=path.slice(root.length);
  } else if (file) return undefined;
  const parts:string[]=[];
  for (const part of path.split("/")) {
    if (!part || part===".") continue;
    if (part==="..") {
      if (!parts.length) return undefined;
      parts.pop();
    } else if (part.includes(":")) return undefined;
    else parts.push(part);
  }
  const name=parts.at(-1);
  if (!name) return undefined;
  return {path:parts.join("/"),name,line:Number.isSafeInteger(line)?line:undefined};
}
