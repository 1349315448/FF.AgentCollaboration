import { useEffect, useState } from "react";
import { request } from "../../services/api";
import { toast } from "../../services/feedback";
import { remoteWorkbench } from "../../services/workbenchPage";

interface PrivacyStatus { locked:boolean; others:number }

export function RemoteAccessStatus({mobile}:{mobile:boolean}) {
  const [status,setStatus] = useState<PrivacyStatus>();
  const [unlocking,setUnlocking] = useState(false);
  useEffect(() => {
    if (!remoteWorkbench) return;
    let pending:AbortController|undefined;
    function refresh() {
      pending?.abort();
      const controller = pending = new AbortController();
      void request<PrivacyStatus>("/access/privacy",{signal:controller.signal}).then(value=>{
        if (!controller.signal.aborted) setStatus(value);
      },error=>{if (!controller.signal.aborted) console.debug("Remote privacy status unavailable",error.name);});
    }
    refresh();
    window.addEventListener("ff:state-changed",refresh);
    return ()=>{pending?.abort();window.removeEventListener("ff:state-changed",refresh);};
  },[]);
  if (!status || (!status.locked && !status.others)) return null;

  async function unlock() {
    setUnlocking(true);
    try {
      await request("/access/privacy/remote-unlock",{method:"POST"});
      setStatus(current=>current && {...current,locked:false});
    } catch (error) {
      toast((error as Error).message);
    } finally { setUnlocking(false); }
  }
  return <div className={mobile?"remote-access-banner":"remote-access-actions"} aria-label="远程连接状态">
    {mobile && status.locked && <span role="status">主电脑已隐私锁屏</span>}
    {status.others > 0 && <button type="button" className="ui-button ui-button--ghost ui-button--compact"
      onClick={()=>window.dispatchEvent(new CustomEvent("ff:open-settings",{detail:"devices"}))}>另有 {status.others} 台设备</button>}
    {status.locked && <button type="button" className="ui-button ui-button--compact" disabled={unlocking} aria-label="解除主电脑锁屏"
      onClick={()=>void unlock()}>{mobile?"解除锁屏":"解除主电脑锁屏"}</button>}
  </div>;
}
