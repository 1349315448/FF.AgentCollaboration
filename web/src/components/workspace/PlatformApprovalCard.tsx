import { useRef, useState } from "react";
import type { PlatformApproval } from "../../store/workbenchStore";
import { request } from "../../services/api";
import { refresh } from "../../runtime/workbench.js";

export function PlatformApprovalCard({windowId,terminal,approval}:{windowId:string;terminal?:string;approval:PlatformApproval}) {
  const busy=useRef(false);
  const [pending,setPending]=useState("");
  const [error,setError]=useState("");
  async function decide(value:string) {
    if (busy.current || !terminal) return;
    busy.current=true;
    setPending(value);
    setError("");
    try {
      await request(`/windows/${windowId}/platform-control`,{method:"POST",body:{terminal,action:"permission",id:approval.id,value}});
      await refresh();
    } catch (err) {
      setError(err instanceof Error ? err.message : "审批提交失败");
      await refresh();
    } finally { busy.current=false; setPending(""); }
  }
  const actions=[["y","允许本次"],...(approval.canAllowAlways && !approval.requiresExplicitConsent ? [["a","始终允许"]] : []),["n","拒绝"]];
  return <section tabIndex={-1} id={"platform-approval-"+windowId} className="platform-approval-card" aria-label="工具审批">
    <div className="platform-approval-head">
      <strong title={approval.tool}>审批 · {approval.tool}</strong>
      <div className="platform-controls">
        {actions.map(([value,label])=><button key={value} type="button" className={`button compact save-progress ${value==="y"?"primary":""}`}
          aria-busy={pending===value || undefined} disabled={!!pending} onClick={()=>void decide(value)}>
          {pending===value?"提交中…":label}</button>)}
      </div>
    </div>
    {approval.detail && approval.tool!==approval.detail && <details><summary title={approval.detail}>{approval.detail}</summary><div>{approval.detail}</div></details>}
    {error && <small role="alert">{error}</small>}
  </section>;
}
