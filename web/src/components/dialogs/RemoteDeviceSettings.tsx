import { useCallback, useEffect, useRef, useState } from "react";
import { request } from "../../services/api";
import { PanelLoading } from "../common/PanelLoading";
import { fullControlWorkbench, remoteWorkbench } from "../../services/workbenchPage";

interface Device { id:string; name:string; kind:string; online:boolean; lastActive:string|null; transport:string }
interface PairKey { format:string; portal:string; code:string; expiresAt:string }
interface Privacy { configured:boolean; locked:boolean; remote:boolean; others:number }

export function RemoteDeviceSettings() {
  const [devices,setDevices]=useState<Device[]|null>(null),[code,setCode]=useState(""),[configured,setConfigured]=useState<boolean>();
  const [privacyFailed,setPrivacyFailed]=useState(false);
  const [listFailed,setListFailed]=useState(false);
  const deviceRequest=useRef<AbortController|null>(null);
  const [key,setKey]=useState<PairKey|null>(null),[qr,setQr]=useState(""),[notice,setNotice]=useState("");
  const [issuing,setIssuing]=useState(false);
  const issueRequest=useRef<AbortController|null>(null);
  const [busy,setBusy]=useState(false),[revoke,setRevoke]=useState<Device|null>(null);
  useEffect(()=>()=>{if(qr)URL.revokeObjectURL(qr);},[qr]);
  const refresh=useCallback((replace=false)=>{
    if (deviceRequest.current && !replace) return;
    deviceRequest.current?.abort();
    const controller=new AbortController();
    deviceRequest.current=controller;
    void request<{devices:Device[]}>("/access/devices",{signal:controller.signal}).then(value=>{
      if (controller.signal.aborted) return;
      setDevices(value.devices);
      setListFailed(false);
    },()=>{
      if (!controller.signal.aborted) setListFailed(true);
    }).finally(()=>{
      if (deviceRequest.current===controller) deviceRequest.current=null;
    });
  },[]);
  useEffect(()=>{
    const privacyRequest=new AbortController();
    refresh();
    if(fullControlWorkbench) void request<Privacy>("/access/privacy",{signal:privacyRequest.signal}).then(value=>{
      if(!privacyRequest.signal.aborted) setConfigured(value.configured);
    },()=>{if(!privacyRequest.signal.aborted) setPrivacyFailed(true);});
    const update=()=>refresh();
    window.addEventListener("ff:state-changed",update);
    return ()=>{
      window.removeEventListener("ff:state-changed",update);
      privacyRequest.abort();
      deviceRequest.current?.abort();
      deviceRequest.current=null;
      issueRequest.current?.abort();
    };
  },[refresh]);

  async function perform(action:()=>Promise<void>) {
    setBusy(true);setNotice("");
    try {await action();}
    catch(error){setNotice((error as Error).message);}
    finally{setBusy(false);}
  }
  async function issue() {
    const controller=new AbortController();
    issueRequest.current=controller;
    setKey(null);setQr("");setIssuing(true);
    try {
      const {default:qrCode}=await import("qrcode-generator");
      const result=await request<PairKey>("/access/devices/key",{method:"POST",signal:controller.signal});
      if(controller.signal.aborted)return;
      const generator=qrCode(0,"M");
      const portal=new URL(result.portal);
      portal.hash=result.code;
      generator.addData(portal.href);
      generator.make();
      setQr(URL.createObjectURL(new Blob([generator.createSvgTag(4)],{type:"image/svg+xml"})));
      setKey(result);
    } finally {
      issueRequest.current=null;
      setIssuing(false);
    }
  }
  function exportKey() {
    if(!key)return;
    const url=URL.createObjectURL(new Blob([JSON.stringify(key)],{type:"application/json"}));
    const anchor=document.createElement("a");
    anchor.href=url;anchor.download="workbench.ffkey";anchor.click();
    setTimeout(()=>URL.revokeObjectURL(url),5000);
  }
  async function disconnect(device:Device,permanent:boolean) {
    await request(`/access/devices/${device.id}?revoke=${permanent}`,{method:"DELETE"});
    setRevoke(null);refresh(true);
  }
  if(devices===null && !listFailed) return <PanelLoading label="正在加载设备列表…"/>;
  if(fullControlWorkbench && configured===undefined && !privacyFailed) return <PanelLoading/>;
  return <section className="remote-device-settings">
    <h3>远程与设备管理</h3>
    {privacyFailed && <p role="alert">无法读取锁屏设置，请重新打开此页。</p>}
    {fullControlWorkbench && !privacyFailed && <>
      {!remoteWorkbench && <form onSubmit={event=>{event.preventDefault();void perform(async()=>{
        await request("/access/privacy/code",{method:"PUT",body:{code}});
        setCode("");setConfigured(true);setNotice("锁屏码已保存");
      });}}>
        <label className="ui-field">{configured?"更换本机锁屏码":"设置本机锁屏码"}
          <input autoComplete="new-password" type="password" minLength={4} maxLength={32} required value={code}
            onChange={event=>setCode(event.target.value)}/>
        </label>
        <button type="submit" className="ui-button" disabled={busy}>保存锁屏码</button>
      </form>}
      <button type="button" className="ui-button" disabled={busy||!configured} aria-busy={issuing} onClick={()=>void perform(issue)}>
        {issuing ? "正在注册远程配对…" : "生成一次性钥匙"}
      </button>
      {key && <div className="remote-device-key">
        <img src={qr} alt="扫描二维码绑定远程设备" width={160} height={160}/>
        <a href={key.portal} target="_blank" rel="noreferrer">打开远程门禁</a>
        <label className="ui-field">配对码<input readOnly value={key.code} onFocus={event=>event.target.select()}/></label>
        <small>有效至 {new Date(key.expiresAt).toLocaleTimeString()}，仅可使用一次</small>
        <button type="button" className="ui-button" onClick={exportKey}>导出 .ffkey</button>
      </div>}
    </>}
    {devices===null && listFailed && <div className="remote-device-controls">
      <small role="alert">设备列表加载失败。</small>
      <button type="button" className="ui-button" onClick={()=>{setListFailed(false);refresh(true);}}>重试</button>
    </div>}
    {devices?.length===0 && <small>尚未绑定远程设备。</small>}
    {devices?.map(device=><div className="remote-device-row" key={device.id}>
      <div className="remote-device-title">
        <strong>{device.name}</strong><span>{device.kind==="phone"?"手机":"电脑"}</span>
        <small className={device.online?"health-ok":"remote-device-offline"}>{device.online?"在线":"离线"}</small>
      </div>
      <small>{device.online ? ({"direct-lan":"内网直连",webrtc:"WebRTC 连接","encrypted-relay":"加密信令通道"})[device.transport] :
        device.lastActive ? `上次活动 ${new Date(device.lastActive).toLocaleString()}`:""}</small>
      <div className="remote-device-controls">
        <button type="button" className="ui-button" disabled={busy||!device.online} onClick={()=>void perform(()=>disconnect(device,false))}>断开</button>
        <button type="button" className="ui-button ui-button--danger" disabled={busy} onClick={()=>setRevoke(device)}>吊销</button>
      </div>
    </div>)}
    {revoke && <div role="alert"><p>吊销「{revoke.name}」后，需重新配对。</p>
      <button type="button" className="ui-button ui-button--danger" disabled={busy} onClick={()=>void perform(()=>disconnect(revoke,true))}>确认吊销</button>
      <button type="button" className="ui-button" onClick={()=>setRevoke(null)}>取消</button>
    </div>}
    <small role="status">{notice}</small>
  </section>;
}
