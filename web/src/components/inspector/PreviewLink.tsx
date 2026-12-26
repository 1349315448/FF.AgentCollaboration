import { openInspectorView } from "../../store/layoutActivity";
import type { ReactNode } from "react";
import { selectedTopicId, snapshot } from "../../store/workbenchStore";
import { toast } from "../../services/feedback";
import { relativeFile } from "../../services/projectReference";

function locate(url:URL) {
  const topic=snapshot?.topics.find(t=>t.id===selectedTopicId);
  if(!topic)return toast("请先选择文件所属小组","error");
  if(url.pathname==="/api/workspace/file"){
    const path=relativeFile(url.searchParams.get("path")??"");
    if(!path||url.searchParams.get("project")!==topic.project)return toast("文件路径无效或不属于当前项目","error");
    openInspectorView({kind:"file",project:topic.project,path});
    return;
  }
  const match=/^\/api\/topics\/([\w-]+)\/chat\/([\w-]+)\/attachments\/([\w.-]+)$/.exec(url.pathname);
  if(match?.[1]!==topic.id)return toast("附件不属于当前小组","error");
  const key=match[3];
  openInspectorView({kind:"attachments",selection:{selected:key,
    files:[{key,name:"群聊附件",route:url.pathname.slice(4)}]}});
}

// 站内仅分派已知只读路由，忽略原链接上携带的下载、回调等参数。
export function PreviewLink({href,children}:{href:string;children:ReactNode}) {
  if(typeof location!=="undefined"){
    let url:URL;
    try { url=new URL(href,location.origin); } catch { return <span>{children}</span>; }
    if(url.origin===location.origin && (url.pathname==="/api/workspace/file" ||
      /^\/api\/topics\/[^/]+\/chat\/[^/]+\/attachments\//.test(url.pathname)))
      return <button className="platform-file-link" title={href} type="button" onClick={()=>locate(url)}>{children}</button>;
  }
  if(href.startsWith("/"))return <span>{children}</span>;
  return <a href={href} target="_blank" rel="noopener noreferrer" title={href}>{children}</a>;
}
