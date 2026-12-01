import {useEffect,useRef,type ReactNode} from "react";

export function RowActions({label,children}:{label:string;children:ReactNode}) {
  const panel=useRef<HTMLDivElement>(null);
  const trigger=useRef<HTMLButtonElement>(null);

  function open(x:number,y:number) {
    const menu=panel.current;
    if (!menu) return;
    if (!menu.matches(":popover-open")) menu.showPopover();
    menu.style.left=Math.max(4,Math.min(x,window.innerWidth-menu.offsetWidth-4))+"px";
    menu.style.top=Math.max(4,Math.min(y,window.innerHeight-menu.offsetHeight-4))+"px";
    menu.querySelector<HTMLButtonElement>("button:enabled")?.focus({preventScroll:true});
  }

  useEffect(()=>{
    const row=trigger.current?.parentElement;
    const context=(event:MouseEvent)=>{
      event.preventDefault();
      open(event.clientX,event.clientY);
    };
    row?.addEventListener("contextmenu",context);
    return ()=>row?.removeEventListener("contextmenu",context);
  },[]);

  return <>
    <button ref={trigger} type="button" className="ui-button ui-button--ghost ui-button--compact row-actions-trigger"
      aria-label={label} title={label} aria-haspopup="dialog" onClick={event=>{
        if (panel.current?.matches(":popover-open")) {panel.current.hidePopover();return;}
        const anchor=event.currentTarget.getBoundingClientRect();
        open(anchor.left,anchor.bottom);
      }}>⋯</button>
    <div ref={panel} popover="auto" className="row-actions" role="dialog" aria-label={label} onClick={event=>{
      if ((event.target as HTMLElement).closest("button")) panel.current?.hidePopover();
    }}>{children}</div>
  </>;
}
