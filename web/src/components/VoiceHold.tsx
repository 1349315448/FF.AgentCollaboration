import {useEffect,useLayoutEffect,useRef,useState} from "react";

type Capture={cancel:()=>void;release:()=>void;authorizing?:()=>boolean};
type Hold={id:number|string;x:number;y:number;timer?:number;starting?:boolean;call?:Capture;discard?:boolean};

export function VoiceHold({mode,disabled,active,begin}:{
  mode:"surface"|"desktop"|"append"|"mic";disabled:boolean;active:boolean;begin:()=>Capture|undefined;
}){
  const hold=useRef<Hold|null>(null);
  const [hint,setHint]=useState("");
  const surface=mode==="surface";
  // The session can finish before pointerup. Retire only its gesture, never release it twice.
  useLayoutEffect(()=>{
    if(!active && hold.current?.call){
      hold.current=null;
      setHint("");
    }
  },[active]);
  function end(cancel:boolean){
    const h=hold.current;
    if(!h)return;
    hold.current=null;
    clearTimeout(h.timer);
    setHint("");
    if(cancel||h.discard)h.call?.cancel();
    else if(h.call)h.call.release();
    else if(surface)document.getElementById("group-chat-input")?.focus();
  }
  useEffect(()=>{
    const abort=()=>end(true);
    const onBlur=()=>{
      const h=hold.current;
      if(h&&!h.starting&&!h.call?.authorizing?.())end(true);
    };
    function key(e:KeyboardEvent){if(e.key==="Escape")abort();}
    window.addEventListener("blur",onBlur);
    window.addEventListener("keydown",key,true);
    document.addEventListener("visibilitychange",abort);
    return ()=>{
      window.removeEventListener("blur",onBlur);
      window.removeEventListener("keydown",key,true);
      document.removeEventListener("visibilitychange",abort);
      abort();
    };
  },[]);
  function start(h:Hold,button:HTMLButtonElement){
    hold.current=h;
    function capture(){
      if(button.disabled||!button.getClientRects().length||document.hidden){end(true);return;}
      // getUserMedia can synchronously blur the window before begin returns.
      // Keep the gesture until pointerup, but honour a real cancel even during startup.
      h.starting=true;
      const session=begin();
      h.starting=false;
      if(hold.current!==h){session?.cancel();return;}
      h.call=session;
      if(!h.call){end(true);return;}
      setHint(mode==="desktop"?"松开转写":"上滑取消");
    }
    if(surface&&typeof h.id==="number")h.timer=window.setTimeout(capture,400);
    else capture();
  }
  const label=surface?"轻点输入，长按说话":mode==="append"?"按住续写":mode==="mic"?"按住语音输入":"按住说";
  const micIcon=mode==="desktop"||mode==="mic";
  return <button type="button" className="voice-toggle" data-mode={mode} disabled={disabled}
    aria-label={label} title="按住语音输入，松开转写" aria-pressed={!!hint} data-discard={hold.current?.discard}
    onContextMenu={e=>e.preventDefault()}
    onPointerDown={e=>{
      if(!e.isPrimary||e.button!==0||hold.current)return;
      e.preventDefault();
      e.currentTarget.setPointerCapture(e.pointerId);
      start({id:e.pointerId,x:e.clientX,y:e.clientY},e.currentTarget);
    }}
    onPointerMove={e=>{
      const h=hold.current;
      if(!h||h.id!==e.pointerId||mode==="desktop"||e.pointerType==="mouse")return;
      if(!h.call){
        if(Math.hypot(e.clientX-h.x,e.clientY-h.y)>10)end(true);
        return;
      }
      h.discard=h.y-e.clientY>44;
      setHint(h.discard?"松开取消":"上滑取消");
    }}
    onPointerCancel={e=>{if(hold.current?.id===e.pointerId)end(true);}}
    onLostPointerCapture={e=>{if(hold.current?.id===e.pointerId)end(true);}}
    onPointerUp={e=>{if(hold.current?.id===e.pointerId)end(false);}}
    onBlur={()=>{if(typeof hold.current?.id==="string")end(true);}}
    onKeyDown={e=>{
      if(e.code!=="Space"&&e.key!=="Enter")return;
      e.preventDefault();
      if(!e.repeat&&!hold.current)start({id:e.code,x:0,y:0},e.currentTarget);
    }}
    onKeyUp={e=>{if(hold.current?.id===e.code){e.preventDefault();end(false);}}}>
    {micIcon&&<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" aria-hidden="true">
      <rect x="9" y="3" width="6" height="12" rx="3"/><path d="M5 11a7 7 0 0 0 14 0M12 18v3m-3 0h6"/>
    </svg>}
    {mode==="mic"?hint&&<small className="voice-mic-hint" role="status">{hint}</small>:hint&&surface?<><span className="hold-wave" aria-hidden="true">
      {[5,9,15,8,19,12,6,14,22,10,16,8,13,7,4].map((height,i)=><i key={i} style={{height}}/>)}
    </span><span>{hold.current?.discard?"松开取消":"松开填入"}</span><small>上滑取消</small></>:<span>{hint||label}</span>}
  </button>;
}
