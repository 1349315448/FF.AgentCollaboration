import { useState } from "react";
import { request } from "../../services/api";
import { remoteWorkbench } from "../../services/workbenchPage";
import { WorkspaceIcon } from "../layout/WorkspaceIcon";

export function OpenFolderButton({route, label="打开所在文件夹", onError}:{
  route:string; label?:string; onError?:(message:string)=>void;
}) {
  const [busy,setBusy]=useState(false);
  const [error,setError]=useState("");
  if (remoteWorkbench) return null;
  async function open() {
    if (busy) return;
    setBusy(true);setError("");
    try { await request(route,{method:"POST"}); }
    catch(e) {
      const message=(e as Error).message;
      if (onError) onError(message);
      else setError(message);
    }
    finally { setBusy(false); }
  }
  return <>
    <button type="button" disabled={busy} title={label} onClick={()=>void open()}>
      <WorkspaceIcon name="files"/>{label}
    </button>
    {!onError && error && <small className="form-error" role="alert">{error}</small>}
  </>;
}
