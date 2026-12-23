import { copyText } from "../../services/clipboard";
import "../../styles/remoteDevices.css";
import { useCallback, useEffect, useRef, useState } from "react";
import { request } from "../../services/api";
import { PanelLoading } from "../common/PanelLoading";
import { fullControlWorkbench, remoteWorkbench } from "../../services/workbenchPage";

const paths:Record<string,string>={"direct-lan":"内网直连","direct-wan":"WebRTC 公网直连","turn-relay":"TURN 中继","encrypted-relay":"加密信令通道","unknown":"未知"};
const reasons:Record<string,string>={"ok":"数据通道已建立","no_candidates":"未找到可用候选","gather_timeout":"候选收集超时","answer_timeout":"等待应答超时","offer_timeout":"等待连接请求超时","dc_probe_timeout":"数据通道探测超时","dc_load_timeout":"直连加载超时","dc_send_error":"数据通道发送失败","channel_timeout":"数据通道建立超时","ice_failed":"网络连通性检查失败","worker_error":"传输组件启动或协商失败","relay_only":"本次仅使用信令通道","unsupported_rtc":"浏览器不支持 WebRTC","unavailable":"主电脑未提供 WebRTC"};
interface Diagnostic {
  traceId:string; stage:string; reason:string; totalMs:number; gatherMs:number; answerMs:number; channelMs:number;
  counts?:{host:number;srflx:number;prflx:number;relay:number;v4:number;v6:number;mdnsSeen:boolean}|null;
}
function RouteDetails({info}:{info:Diagnostic}) {
  const c=info.counts;
  return <details>
    <summary>连接详情 · {info.traceId}</summary>
    <small>阶段 {info.stage} · 共 {info.totalMs} ms · 收集 {info.gatherMs} ms · 应答（含收集）{info.answerMs} ms · 通道 {info.channelMs} ms</small>
    {c && <div><small>host {c.host} · srflx {c.srflx} · prflx {c.prflx} · relay {c.relay} · IPv4 {c.v4} · IPv6 {c.v6} · mDNS {c.mdnsSeen?"有":"无"}</small></div>}
  </details>;
}
interface Device { diagnostic?:Diagnostic; id:string; name:string; kind:string; online:boolean; lastActive:string|null; transport:string }
interface PairKey { format:string; portal:string; code:string; expiresAt:string }
interface Privacy { configured:boolean; locked:boolean; remote:boolean; others:number }

export function RemoteDeviceSettings() {
  const [devices,setDevices]=useState<Device[]|null>(null),[code,setCode]=useState(""),[configured,setConfigured]=useState<boolean>();
  const [privacyFailed,setPrivacyFailed]=useState(false);
  const [listFailed,setListFailed]=useState(false);
  const deviceRequest=useRef<AbortController|null>(null);
  const [key,setKey]=useState<PairKey|null>(null),[qr,setQr]=useState(""),[notice,setNotice]=useState("");
  const [codeRevision,setCodeRevision]=useState(0);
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
    anchor.href=url;
    anchor.download="workbench.ffkey";
    document.body.appendChild(anchor);
    try {
      anchor.click();
      setNotice("已触发下载 workbench.ffkey");
    } finally {
      anchor.remove();
      setTimeout(()=>URL.revokeObjectURL(url),60_000);
    }
  }
  async function disconnect(device:Device,permanent:boolean) {
    await request(`/access/devices/${device.id}?revoke=${permanent}`,{method:"DELETE"});
    setRevoke(null);refresh(true);
  }
  if(devices===null && !listFailed) return <PanelLoading label="正在加载设备列表…"/>;
  if(fullControlWorkbench && configured===undefined && !privacyFailed) return <PanelLoading/>;
  return <div className="remote-device-settings">
    {fullControlWorkbench && <div className="ui-card ui-section">
      <div className="device-heading"><h3>隐私锁屏码</h3>
        {configured!==undefined && <span className="device-badge" data-online={configured}>{configured?"已设置":"未设置"}</span>}
      </div>
      {privacyFailed ? <p role="alert">无法读取锁屏设置，请重新打开此页。</p> :
       remoteWorkbench ? <small>请在主电脑上设置或更换锁屏码。</small> :
       <form className="device-input" onSubmit={event=>{event.preventDefault();void perform(async()=>{
        await request("/access/privacy/code",{method:"PUT",body:{code}});
        setCode("");setCodeRevision(v=>v+1);setConfigured(true);setNotice("锁屏码已保存");
      });}}>
        <input key={codeRevision} className="ui-input" aria-label={configured?"更换本机锁屏码":"设置本机锁屏码"} placeholder={configured?"输入新锁屏码（4–32 位）":"设置锁屏码（4–32 位）"}
          autoComplete="new-password" disabled={busy} type="password" minLength={4} maxLength={32} required value={code}
          onChange={event=>setCode(event.target.value)}/>
        <button type="submit" className="ui-button" disabled={busy}>保存锁屏码</button>
      </form>}
    </div>}
    {fullControlWorkbench && !privacyFailed && <div className="ui-card ui-section">
      <div className="device-heading"><h3>扫码添加设备</h3>
        <button type="button" className="ui-button ui-button--primary" disabled={busy||!configured} aria-busy={issuing} onClick={()=>void perform(issue)}>
          {issuing ? "正在注册远程配对…" : "生成一次性钥匙"}
        </button>
      </div>
      {!configured && <small>请先设置锁屏码</small>}
      {key && <div className="remote-device-key">
        <img src={qr} alt="扫描二维码绑定远程设备" width={156} height={156}/>
        <div className="device-pair-info">
          <strong>配对码</strong>
          <input className="ui-input" aria-label="配对码" readOnly value={key.code} onFocus={event=>event.target.select()}/>
          <small>有效至 {new Date(key.expiresAt).toLocaleTimeString("zh-CN",{hour12:false})} · 仅可使用一次</small>
          <div className="device-actions">
            <button type="button" className="ui-button" onClick={()=>void copyText(key.code).then(()=>setNotice("配对码已复制"),()=>setNotice("复制失败，请手动复制配对码"))}>复制配对码</button>
            <a className="ui-button" href={key.portal} target="_blank" rel="noopener noreferrer">打开远程门禁</a>
            <button type="button" className="ui-button" onClick={exportKey}>导出 .ffkey</button>
          </div>
        </div>
      </div>}
    </div>}
    {notice && <small role="status">{notice}</small>}
    <div className="ui-card ui-section">
      <div className="device-heading"><h3>已授权设备</h3>{devices && <span className="device-badge">{devices.length}</span>}</div>
      {listFailed && <div className="device-heading">
        <small role="alert">设备列表加载失败。</small>
        <button type="button" className="ui-button" onClick={()=>{setListFailed(false);refresh(true);}}>重试</button>
      </div>}
      {!listFailed && devices?.length===0 && <small className="device-empty">尚未绑定远程设备。</small>}
      {devices?.map(device=><div className="remote-device-row" key={device.id}>
        <div className="remote-device-title">
          <span className="device-badge">{device.kind==="phone"?"手机":"电脑"}</span>
          <strong>{device.name}</strong>
          <small className="device-badge" data-online={device.online}>{device.online?"在线":"离线"}</small>
        </div>
        <div className="device-heading">
          <small>{device.online ? (paths[device.transport]??"未知") + (device.diagnostic?" · "+(reasons[device.diagnostic.reason]??"原因未知"):"") :
            device.lastActive ? "上次活动 "+new Date(device.lastActive).toLocaleString():"暂无活动记录"}</small>
          <div className="remote-device-controls">
            <button type="button" className="ui-button ui-button--compact" disabled={busy||!device.online} onClick={()=>void perform(()=>disconnect(device,false))}>断开</button>
            <button type="button" className="ui-button ui-button--compact ui-button--danger" disabled={busy} onClick={()=>setRevoke(device)}>吊销</button>
          </div>
        </div>
        {device.online && device.diagnostic && <RouteDetails info={device.diagnostic}/>}
        {revoke?.id===device.id && <div className="device-revoke device-heading" role="alert">
          <span>吊销「{device.name}」后，需重新配对。</span>
          <div className="remote-device-controls">
            <button type="button" className="ui-button" disabled={busy} onClick={()=>setRevoke(null)}>取消</button>
            <button type="button" className="ui-button ui-button--danger" disabled={busy} onClick={()=>void perform(()=>disconnect(device,true))}>确认吊销</button>
          </div>
        </div>}
      </div>)}
    </div>
  </div>;
}
