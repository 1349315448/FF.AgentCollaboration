import {useState} from "react";
import {confirmAction, toast} from "../../services/feedback";

export function RevokeCooperation({name, revoke, description, tree=false}:{
  name:string; revoke:()=>Promise<unknown>; description?:string; tree?:boolean
}) {
  const [busy,setBusy] = useState(false);
  async function remove() {
    setBusy(true);
    try {
      if (!await confirmAction("解除与「"+name+"」的协作？"+(description?"\n"+description:""), {
        title:"解除协作", confirmLabel:"解除", danger:true
      })) return;
      await revoke();
      toast("已解除与「"+name+"」的协作。","success");
    } catch(error) {
      toast(error instanceof Error ? error.message : "解除协作失败。","error");
    } finally { setBusy(false); }
  }
  return <button type="button" className={tree?"ui-button ui-button--ghost ui-button--compact tree-revoke":"ui-button ui-button--danger"}
    disabled={busy} aria-label={"解除与"+name+"的协作"} onClick={()=>void remove()}>解除</button>;
}
