import { useLayoutEffect, useRef, useState, type FormEvent } from "react";
import { request } from "../../services/api";
import { copyText } from "../../services/clipboard";
import type { SecretMetadata } from "../../services/secrets";

export function RevealSecret({secret,close}:{secret:SecretMetadata; close:()=>void}) {
  const dialog=useRef<HTMLDialogElement>(null);
  const pending=useRef<AbortController|null>(null);
  const [value,setValue]=useState<string>();
  const [busy,setBusy]=useState(false);
  const [error,setError]=useState("");
  const [copied,setCopied]=useState(false);
  const [seconds,setSeconds]=useState(30);
  useLayoutEffect(()=>{
    const el=dialog.current!;
    el.showModal();
    const dismiss=()=>el.close();
    const visibility=()=>{ if(document.hidden) dismiss(); };
    document.addEventListener("visibilitychange",visibility);
    window.addEventListener("pagehide",dismiss);
    return ()=>{
      pending.current?.abort();
      document.removeEventListener("visibilitychange",visibility);
      window.removeEventListener("pagehide",dismiss);
      el.close();
    };
  },[]);
  useLayoutEffect(()=>{
    if(value===undefined) return;
    const until=Date.now()+30000;
    const timer=setTimeout(()=>dialog.current?.close(),30000);
    const interval=setInterval(()=>setSeconds(Math.max(0,Math.ceil((until-Date.now())/1000))),1000);
    return ()=>{clearTimeout(timer);clearInterval(interval);};
  },[value]);

  async function reveal(event:FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const input=event.currentTarget.elements.namedItem("code") as HTMLInputElement;
    const controller=new AbortController();
    pending.current=controller;
    setBusy(true); setError("");
    const lookup=request<{value:string}>("/secrets/"+secret.id+"/reveal",{
      method:"POST",body:{code:input.value,revision:secret.revision},signal:controller.signal
    });
    input.value="";
    try {
      const result=await lookup;
      if(!controller.signal.aborted && dialog.current?.open && !document.hidden) setValue(result.value);
    } catch(err) {
      if(!controller.signal.aborted) setError((err as Error).message);
    } finally {setBusy(false);}
  }

  return <dialog className="secret-reveal" ref={dialog} aria-labelledby="secret-reveal-title"
    onClose={()=>{pending.current?.abort();setValue(undefined);close();}}>
    <form className="secret-form" autoComplete="off" onSubmit={reveal}>
      <h3 id="secret-reveal-title">临时查看 · {secret.name}</h3>
      {value===undefined ? <label className="ui-field">输入工作台锁屏码
        <input name="code" type="password" autoComplete="off" autoFocus required maxLength={32} disabled={busy}/>
      </label> : <>
        <pre>{value}</pre><small role="status">{seconds} 秒后自动隐藏，复制后请注意剪贴板安全。</small>
      </>}
      {error && <p className="form-error" role="alert">{error}</p>}
      <div className="secret-actions">
        <button className="ui-button" type="button" onClick={()=>dialog.current?.close()}>关闭</button>
        {value===undefined ? <button className="ui-button ui-button--primary" disabled={busy}>验证并查看</button>
          : <button className="ui-button ui-button--primary" type="button" onClick={()=>void copyText(value)
            .then(()=>setCopied(true),err=>setError(err.message))}>{copied?"已复制":"复制"}</button>}
      </div>
    </form>
  </dialog>;
}
