import {useEffect,useRef,useState,type ReactNode} from "react";
import {remoteWorkbench} from "../services/workbenchPage";

const bridge=remoteWorkbench && location.pathname==="/portal/bridge";

// Native element loads cannot use the MessagePort. Keep API paths off the network.
export function useMediaUrl(path:string,enabled=true,pdf=false) {
  const [media,setMedia]=useState<{path:string;url:string}>();
  useEffect(()=>{
    if(!bridge || !enabled)return;
    const controller=new AbortController();
    let url:string|undefined;
    void fetch(path,{signal:controller.signal}).then(async response=>{
      if(!response.ok)throw new Error();
      const blob=await response.blob();
      if(controller.signal.aborted)return;
      url=URL.createObjectURL(pdf?blob.slice(0,blob.size,"application/pdf"):blob);
      setMedia({path,url});
    }).catch(()=>{if(!controller.signal.aborted)setMedia({path,url:""});});
    return ()=>{controller.abort();if(url)URL.revokeObjectURL(url);};
  },[path,enabled,pdf]);
  return bridge && enabled ? media?.path===path?media.url:undefined : path;
}

export function ApiImage({src,alt,lazy}:{src:string;alt:string;lazy?:boolean}) {
  const ref=useRef<HTMLImageElement>(null);
  const [ready,setReady]=useState(!bridge || !lazy || !window.IntersectionObserver);
  useEffect(()=>{
    if(ready || !ref.current)return;
    const observer=new IntersectionObserver(entries=>{if(entries.some(e=>e.isIntersecting))setReady(true);});
    observer.observe(ref.current);
    return ()=>observer.disconnect();
  },[ready]);
  const url=useMediaUrl(src,ready);
  return <img ref={ref} loading={lazy?"lazy":undefined} src={ready && url || undefined} alt={alt}/>;
}

export function ApiDownload({href,download,className,children}:{href:string;download:string;className?:string;children:ReactNode}) {
  const [state,setState]=useState("");
  if(!bridge)return <a className={className} href={href} download={download}>{children}</a>;
  async function save() {
    setState("下载中…");
    try {
      const result=await fetch(href);
      if(!result.ok)throw new Error();
      const data=await result.blob();
      const link=document.createElement("a");
      link.href=URL.createObjectURL(data.slice(0,data.size,"application/octet-stream"));
      link.download=download;
      link.click();
      setTimeout(()=>URL.revokeObjectURL(link.href),60000);
      setState("");
    } catch {setState("下载失败，重试");}
  }
  return <button type="button" className={className??"text-button"} disabled={state==="下载中…"} onClick={save}>{state||children}</button>;
}
