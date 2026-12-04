import { useEffect, useState } from "react";
import { request } from "../../services/api";
import { fullControlWorkbench, remoteWorkbench } from "../../services/workbenchPage";

interface Device { id:string; name:string; kind:string; online:boolean; lastActive:string|null; transport:string }
interface PairKey { format:string; portal:string; code:string; expiresAt:string }
interface Privacy { configured:boolean; locked:boolean; remote:boolean; others:number }

export function RemoteUnlockButton() {
  const [locked,setLocked]=useState(false);
  const [others,setOthers]=useState(0);
  useEffect(()=>{
    if(!remoteWorkbench)return;
    const update=()=>void request<Privacy>("/access/privacy").then(value=>{
      setLocked(value.locked);setOthers(value.others);
    }).catch(()=>{});
    update();
    window.addEventListener("ff:state-changed",update);
    return ()=>window.removeEventListener("ff:state-changed",update);
  },[]);
  return <>{locked && <button type="button" className="ui-button ui-button--compact" onClick={()=>void request("/access/privacy/remote-unlock",{method:"POST"}).catch(
    error=>window.dispatchEvent(new CustomEvent("ff:toast",{detail:(error as Error).message}))) }>
    解除主电脑锁屏
  </button>}
  {others>0 && <button type="button" className="ui-button ui-button--ghost ui-button--compact" title="默认保持多台设备同时在线"
    onClick={()=>window.dispatchEvent(new CustomEvent("ff:open-settings",{detail:"devices"}))}>另有 {others} 台设备</button>}</>;
}

export function RemoteDeviceSettings() {
  const [devices,setDevices]=useState<Device[]>([]),[code,setCode]=useState(""),[configured,setConfigured]=useState(false);
  const [key,setKey]=useState<PairKey|null>(null),[qr,setQr]=useState(""),[notice,setNotice]=useState("");
  const [busy,setBusy]=useState(false),[revoke,setRevoke]=useState<Device|null>(null);
  useEffect(()=>()=>{if(qr)URL.revokeObjectURL(qr);},[qr]);
  const refresh=()=>void request<{devices:Device[]}>("/access/devices").then(value=>setDevices(value.devices)).catch(()=>{});
  useEffect(()=>{
    refresh();
    void request<Privacy>("/access/privacy").then(value=>setConfigured(value.configured)).catch(()=>{});
    window.addEventListener("ff:state-changed",refresh);
    return ()=>window.removeEventListener("ff:state-changed",refresh);
  },[]);

  async function perform(action:()=>Promise<void>) {
    setBusy(true);setNotice("");
    try {await action();}
    catch(error){setNotice((error as Error).message);}
    finally{setBusy(false);}
  }
  async function issue() {
    const result=await request<PairKey>("/access/devices/key",{method:"POST"});
    const {default:qrCode}=await import("qrcode-generator");
    const generator=qrCode(0,"M");
    const portal=new URL(result.portal);
    portal.hash=result.code;
    generator.addData(portal.href);
    generator.make();
    setQr(URL.createObjectURL(new Blob([generator.createSvgTag(4)],{type:"image/svg+xml"})));
    setKey(result);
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
    setRevoke(null);refresh();
  }
  return <section className="remote-device-settings">
    <h3>远程与设备管理</h3>
    {fullControlWorkbench && <>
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
      <button type="button" className="ui-button" disabled={busy||!configured} onClick={()=>void perform(issue)}>生成一次性钥匙</button>
      {key && <div className="remote-device-key">
        <img src={qr} alt="扫描二维码绑定远程设备" width={160} height={160}/>
        <a href={key.portal} target="_blank" rel="noreferrer">打开远程门禁</a>
        <label className="ui-field">配对码<input readOnly value={key.code} onFocus={event=>event.target.select()}/></label>
        <small>有效至 {new Date(key.expiresAt).toLocaleTimeString()}，仅可使用一次</small>
        <button type="button" className="ui-button" onClick={exportKey}>导出 .ffkey</button>
      </div>}
    </>}
    {devices.map(device=><div className="remote-device-row" key={device.id}>
      <span><strong>{device.name}</strong> · {device.kind==="phone"?"手机":"电脑"} · {device.online?"在线":"离线"}</span>
      <small>{device.online ? ({"direct-lan":"内网直连",webrtc:"WebRTC 连接","encrypted-relay":"加密信令通道"})[device.transport] :
        device.lastActive ? `上次活动 ${new Date(device.lastActive).toLocaleString()}`:""}</small>
      <button type="button" className="ui-button" disabled={busy||!device.online} onClick={()=>void perform(()=>disconnect(device,false))}>断开</button>
      <button type="button" className="ui-button ui-button--danger" disabled={busy} onClick={()=>setRevoke(device)}>吊销</button>
    </div>)}
    {revoke && <div role="alert"><p>吊销「{revoke.name}」后，需重新配对。</p>
      <button type="button" className="ui-button ui-button--danger" disabled={busy} onClick={()=>void perform(()=>disconnect(revoke,true))}>确认吊销</button>
      <button type="button" className="ui-button" onClick={()=>setRevoke(null)}>取消</button>
    </div>}
    <small role="status">{notice}</small>
  </section>;
}
