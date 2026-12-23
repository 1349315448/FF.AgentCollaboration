import {useEffect, useLayoutEffect, useRef, useSyncExternalStore} from "react";
import {currentConfirmation, resolveConfirmation, subscribeFeedback} from "../../services/feedback";

import {currentToast,dismissNotice,subscribeNotices} from "../../store/notifications";

export function ConfirmDialog() {
  const item = useSyncExternalStore(subscribeFeedback, currentConfirmation);
  const dialog = useRef<HTMLDialogElement>(null);
  useLayoutEffect(() => {
    const element = dialog.current;
    if (!item || !element || element.open) return;
    element.returnValue = "";
    element.showModal();
    element.querySelector<HTMLButtonElement>('[value="cancel"]')?.focus();
  }, [item]);

  return <dialog ref={dialog} className="ui-dialog ui-dialog--small" id="confirm-action"
    aria-labelledby="confirm-action-title" aria-describedby="confirm-action-message"
    onClose={event=>{if (item) resolveConfirmation(item, event.currentTarget.returnValue==="confirm");}}>
    <form method="dialog">
      <header className="ui-dialog-header"><h2 id="confirm-action-title">{item?.title??"确认操作"}</h2></header>
      <p className="ui-dialog-body" id="confirm-action-message">{item?.message}</p>
      <footer className="ui-dialog-footer">
        <button type="submit" className="ui-button ui-button--secondary" value="cancel">取消</button>
        <button type="submit" className={"ui-button ui-button--"+(item?.danger?"danger":"primary")} value="confirm">
          {item?.confirmLabel??"确认"}
        </button>
      </footer>
    </form>
  </dialog>;
}

export function Toast() {
  const item = useSyncExternalStore(subscribeNotices, currentToast);
  const notice = useRef<HTMLDivElement>(null);
  useEffect(() => {
    const element = notice.current;
    if (!item || !element) return;
    element.showPopover?.();
    const timer = window.setTimeout(()=>dismissNotice(item.id), item.durationMs??(item.kind==="error"?6000:2000));
    return () => { window.clearTimeout(timer); element.hidePopover?.(); };
  }, [item]);
  return <div className="ui-toast" popover="manual" ref={notice} hidden={!item}
    data-kind={item?.kind} role={item?.kind==="error"?"alert":"status"}>{item?.title}</div>;
}
