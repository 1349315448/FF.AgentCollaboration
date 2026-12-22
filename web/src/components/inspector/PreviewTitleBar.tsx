import type { ReactNode } from "react";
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
  path,
  openFolderRoute,
  onError,
  leading,
  children,
}: {
  path?: string;
  openFolderRoute?: string;
  onError?: (message: string) => void;
  leading?: ReactNode;
  children?: ReactNode;
}) {
  if (!path && !openFolderRoute && !children) return null;
  return (
    <div className="file-caption preview-titlebar">
      {leading}
      <span className="preview-titlebar-path" title={path || undefined}>{path || ""}</span>
      <div className="preview-titlebar-actions">
        {children}
        {openFolderRoute && <OpenFolderButton key={openFolderRoute} route={openFolderRoute} onError={onError} />}
      </div>
    </div>
  );
}
