import { useState, type ReactNode } from "react";
import { remoteWorkbench } from "../../services/workbenchPage";
import { OpenFolderButton } from "./OpenFolderButton";

export function formatLocalPath(project?: string, relPath?: string) {
  const cleanRel = relPath?.replace(/^[/\\]+/, "") ?? "";
  if (remoteWorkbench || !project) return cleanRel || project || "";
  if (!cleanRel) return project;
  const sep = project.includes("\\") ? "\\" : "/";
  const base = project.replace(/[/\\]+$/, "");
  return base + sep + cleanRel.replace(/[/\\]+/g, sep);
}

export function PreviewTitleBar({
  path,back,
  openFolderRoute,
  onError,
  leading,
  children,
}: {
  path?: string;
  back?:()=>void;
  openFolderRoute?: string;
  onError?: (message: string) => void;
  leading?: ReactNode;
  children?: ReactNode;
}) {
  const [more,show]=useState(false);
  const title=path?.replace(/[/\\]+$/,"")||path||"";
  const start=Math.max(title.lastIndexOf("/"),title.lastIndexOf("\\"))+1;
  if (!path && !openFolderRoute && !children) return null;
  return (
    <div className="file-caption preview-titlebar" data-compactable={!!back} onKeyDown={e=>{
      if(more && e.key==="Escape"){
        e.stopPropagation();e.preventDefault();show(false);
        e.currentTarget.querySelector<HTMLButtonElement>(".preview-more")?.focus();
      }
    }}
      onBlur={e=>{if(!e.currentTarget.contains(e.relatedTarget))show(false);}}>
      {back&&<button className="preview-back ui-button ui-button--ghost" type="button" onClick={back}>← 返回</button>}
      {leading}
      <span className="preview-titlebar-path" title={path || undefined}>
        <span className="preview-directory">{title.slice(0,start)}</span>
        <bdi dir="ltr" className="preview-name">{title.slice(start)}</bdi>
      </span>
      {back&&<button className="preview-more" type="button" aria-haspopup="menu" aria-expanded={more}
        onClick={e=>{e.currentTarget.focus();show(!more);}}>更多</button>}
      <div className="preview-titlebar-actions" data-open={more} onClick={()=>show(false)}>
        {children}
        {openFolderRoute && <OpenFolderButton key={openFolderRoute} route={openFolderRoute} onError={onError} />}
      </div>
    </div>
  );
}
