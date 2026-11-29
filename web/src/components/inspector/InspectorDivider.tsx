export function InspectorDivider({label,width,storageKey,onResize}:{
  label:string; width:number; storageKey:string; onResize:(width:number)=>void
}) {
  function resize(handle:HTMLElement, requested:number) {
    const next=Math.round(Math.max(160,Math.min(480,handle.parentElement!.clientWidth*.55,requested)));
    onResize(next);
    return next;
  }
  return <div className="file-tree-divider" role="separator" aria-label={label} aria-orientation="vertical"
    aria-valuemin={160} aria-valuemax={480} aria-valuenow={width} tabIndex={0}
    onPointerDown={event=>{
      if(event.button!==0)return;
      event.preventDefault();
      event.currentTarget.setPointerCapture(event.pointerId);
    }}
    onPointerMove={event=>{
      const handle=event.currentTarget;
      if(handle.hasPointerCapture(event.pointerId))
        resize(handle,event.clientX-handle.parentElement!.getBoundingClientRect().left);
    }}
    onLostPointerCapture={()=>localStorage.setItem(storageKey,String(width))}
    onKeyDown={event=>{
      const current=event.currentTarget.previousElementSibling!.getBoundingClientRect().width;
      const next=({ArrowLeft:current-16,ArrowRight:current+16,Home:160,End:480})[event.key];
      if(next===undefined)return;
      event.preventDefault();
      localStorage.setItem(storageKey,String(resize(event.currentTarget,next)));
    }}/>;
}
