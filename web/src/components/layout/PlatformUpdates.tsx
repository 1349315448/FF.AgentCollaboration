import {useEffect,useRef,useState} from "react";
import {request} from "../../services/api";
import {fullControlWorkbench,remoteWorkbench} from "../../services/workbenchPage";
import {confirmAction} from "../../services/feedback";

export interface ReleaseStatus {
  current:string;
  available?:string|null;
  notes?:string|null;
  configured:boolean;
  managed:boolean;
  progress:{phase:string;error?:string;downloadedBytes?:number;totalBytes?:number|null};
  last?:{id:string;status:string;version:string};
}
interface LocalPreview {ticket:string;version:string;rid:string;taskCount:number}
interface PlatformStatus {release:ReleaseStatus;tasks:{id:string;assigned:boolean}[]}

const phaseText:Record<string,string>={
  downloading:"正在下载安装包…",verifying:"正在校验安装包…",installing:"正在安装…",
  waiting:"等待 Agent 空闲…",restarting:"正在重启工作台…"
};
const megabytes=(bytes:number)=>(bytes/(1024*1024)).toLocaleString("zh-CN",{maximumFractionDigits:1});

export function PlatformUpdates({version}:{version:string}) {
  const dialog=useRef<HTMLDialogElement>(null);
  const [state,setState]=useState<PlatformStatus>();
  const [running,setRunning]=useState<string>();
  const [feedback,setFeedback]=useState("");
  const [checking,setChecking]=useState(false);
  const picker=useRef<HTMLInputElement>(null);
  const upload=useRef<AbortController|null>(null);
  const [applying,setApplying]=useState(false);
  const [reading,setReading]=useState(false);
  const [preview,setPreview]=useState<LocalPreview>();
  const localAllowed=fullControlWorkbench && !remoteWorkbench;
  const release=state?.release;
  const phase=release?.progress.phase;
  const updating=!!running || !!phase && Object.hasOwn(phaseText,phase);

  useEffect(()=>{void request<PlatformStatus>("/updates").then(setState).catch(()=>{});},[]);

  useEffect(()=>{
    if(!updating)return;
    const control=new AbortController();
    let timer:number|undefined;
    async function poll(){
      try{
        const next=await request<PlatformStatus>("/updates/progress",{signal:control.signal});
        if(control.signal.aborted)return;
        setState(previous=>({release:{...next.release,available:previous?.release.available,notes:previous?.release.notes},tasks:next.tasks}));
        if(running && next.release.last?.id===running){
          if(next.release.last.status==="applied"){window.location.reload();return;}
          setFeedback("启动检查失败，已恢复原版。");setRunning(undefined);return;
        }
        setFeedback("");
        if(["failed","cancelled"].includes(next.release.progress.phase))setRunning(undefined);
      }catch{
        if(!control.signal.aborted)setFeedback("正在等待工作台重新连接…");
      }
      if(!control.signal.aborted)timer=window.setTimeout(poll,1000);
    }
    void poll();
    return ()=>{control.abort();window.clearTimeout(timer);};
  },[running,updating]);

  async function check(){
    setChecking(true);setFeedback("");
    try{setState(await request<PlatformStatus>("/updates"));}
    catch(error){setFeedback((error as Error).message);}
    finally{setChecking(false);}
  }

  async function start(){
    setChecking(true);setFeedback("");
    try{
      const next=await request<{id:string}>("/updates",{method:"POST",body:{
        action:"apply",mode:"now",version:release?.available,tasks:state?.tasks.filter(task=>!task.assigned).map(task=>task.id)
      }});
      setRunning(next.id);
    }catch(error){setFeedback((error as Error).message);}
    finally{setChecking(false);}
  }

  function discard(){
    upload.current?.abort();
    if(preview)void request("/updates/local/discard",{method:"POST",body:{ticket:preview.ticket}})
      .catch(()=>{/* 页面关闭或超时后宿主也会回收临时文件。 */});
    setPreview(undefined);
    setFeedback("");
  }

  async function inspect(file:File){
    discard();
    if(!file.size || file.size>512*1024*1024){setFeedback("请选择不超过 512 MB 的非空安装包。");return;}
    const controller=new AbortController();
    upload.current=controller;
    setReading(true);
    try{
      const result=await request<LocalPreview>("/updates/local/preview",{method:"POST",body:file,signal:controller.signal});
      if(!controller.signal.aborted)setPreview(result);
    }catch(error){if(!controller.signal.aborted)setFeedback((error as Error).message);}
    finally{if(upload.current===controller){setReading(false);upload.current=null;}}
  }

  async function installLocal(item:LocalPreview){
    setApplying(true);
    try{
      const next=await request<{id:string}>("/updates/local/apply",{method:"POST",body:{ticket:item.ticket}});
      setPreview(undefined);
      setFeedback("");
      setRunning(next.id);
    }catch(error){setPreview(undefined);setFeedback((error as Error).message);}
    finally{setApplying(false);}
  }

  const busy=updating||checking||reading||applying;
  const downloaded=release?.progress.downloadedBytes??0,total=release?.progress.totalBytes??0;
  const percent=total>0?Math.min(100,Math.floor(downloaded/total*100)):undefined;
  return <>
    <button type="button" className="text-button brand-version platform-version" aria-label={"软件版本 "+version} title={release?.available?"有可用更新":"检查更新"}
      onClick={()=>{dialog.current?.showModal();if(!busy && !preview)void check();}}>
      {release?.available&&<svg viewBox="0 0 16 16" width="13" height="13" fill="none" stroke="currentColor" aria-label="有可用更新"><path d="M8 12V3m-4 4 4-4 4 4" strokeWidth="1.5"/></svg>}
      {version}
    </button>
    <dialog ref={dialog} onClose={()=>{if(!applying)discard();}} closedby="any" aria-labelledby="platform-update-title" className="platform-update-dialog">
      <header className="dialog-header"><h2 id="platform-update-title">工作台更新</h2>
        <button type="button" className="icon-button" aria-label="关闭更新" onClick={()=>dialog.current?.close()}>×</button></header>
      <div className="dialog-body fed-fields">
        {localAllowed && !updating && <section className="local-update">
          <input ref={picker} type="file" hidden accept=".zip,.tar.gz,.gz" onChange={e=>{
            const file=e.currentTarget.files?.[0];e.currentTarget.value="";
            if(file)void inspect(file);
          }}/>
          <button type="button" className="button" disabled={reading || !!preview} onClick={()=>picker.current?.click()}>本地更新 · 选择安装包</button>
          <small>无需连接 GitHub。请选择当前系统的官方 ZIP 或 tar.gz 原包，无需解压。</small>
        </section>}
        {preview ? <div>
          <strong>签名已验证 · {version} → v{preview.version}（{preview.rid}）</strong>
          <p>更新会关闭正在运行的终端并重启工作台。{preview.taskCount>0 && <>重启后将恢复 {preview.taskCount} 条已登记任务。</>}</p>
        </div> : !reading && <>
        <p>{version}{release?.available&&<strong> → v{release.available}</strong>}</p>
        {release?.notes&&<p className="platform-update-notes">{release.notes}</p>}
        {release&&!release.managed&&<small>请使用支持更新的启动器打开工作台。</small>}
        {release&&!release.configured&&<small>请先在安装目录配置发布公钥。</small>}
        </>}
        {phase==="downloading"&&<div className="platform-download-progress">
          <progress aria-label="安装包下载进度" max={100} value={percent}/>
          <small>{total>0?`${megabytes(downloaded)} / ${megabytes(total)} MB · ${percent}%`:`${megabytes(downloaded)} MB`}</small>
        </div>}
        <small role="status">{reading?"正在校验本地安装包…":preview?"":feedback||release?.progress.error||(phase&&phaseText[phase])||
          (running?"正在准备更新…":checking?"正在检查版本…":"")}</small>
      </div>
      <footer className="dialog-footer">
        {preview ? <>
          <button type="button" className="text-button" disabled={applying} onClick={discard}>取消</button>
          <button type="button" className="button primary" disabled={applying} onClick={()=>void installLocal(preview)}>更新并重启</button>
        </> : <>
        <button type="button" className="text-button" disabled={busy} onClick={()=>void check()}>重新检查</button>
        <button type="button" className="button primary" disabled={busy||!release?.managed||!release?.available} onClick={async()=>{
          const pending=state?.tasks.filter(task=>!task.assigned).length??0;
          if(await confirmAction("更新会重启工作台并关闭正在运行的终端。"+(pending?"重启后将恢复 "+pending+" 条已登记的任务。":""), {confirmLabel:"更新并重启", danger:true})) await start();
        }}>立即更新</button>
        </>}
      </footer>
    </dialog>
  </>;
}
