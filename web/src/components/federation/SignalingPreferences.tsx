import {useEffect, useState} from "react";
import {request} from "../../services/api";
import {confirmAction} from "../../services/feedback";
import type {ReleaseStatus} from "../layout/PlatformUpdates";
import {WorkspaceIcon} from "../layout/WorkspaceIcon";
import "./federation.css";

interface IceServer { url:string; username:string|null; hasCredential:boolean }
interface IceDraft { url:string; username:string; credential:string }

interface Settings {
  origin:string|null;
  fingerprint:string|null;
  connectAddress?:string|null;
  hasSigningKey:boolean;
  iceServers?:IceServer[];
  bridgeBlockReason?:string|null;
  readError:boolean;
}

const path = "/peers/signaling/settings";

export function SignalingPreferences({active}:{active:boolean}) {
  const [saved,setSaved] = useState<Settings>();
  const [revealed,setRevealed] = useState(false);
  const [origin,setOrigin] = useState("");
  const [fingerprint,setFingerprint] = useState("");
  const [connectAddress,setConnectAddress] = useState("");
  const [key,setKey] = useState("");
  const [removeKey,setRemoveKey] = useState(false);
  const [iceServers,setIceServers] = useState<IceDraft[]>([]);
  const [busy,setBusy] = useState(false);
  const [feedback,setFeedback] = useState("");
  const [release,setRelease]=useState<ReleaseStatus>();
  const [updateId,setUpdateId]=useState<string>();
  const [maintenanceKey,setMaintenanceKey]=useState("");

  function apply(settings:Settings) {
    setSaved(settings);
    setOrigin(settings.origin ?? "");
    setFingerprint(settings.fingerprint ?? "");
    setConnectAddress(settings.connectAddress ?? "");
    setKey("");
    setRemoveKey(false);
    setIceServers((settings.iceServers ?? []).map(server=>({url:server.url,username:server.username ?? "",credential:""})));
  }

  useEffect(()=>{
    setRevealed(false);
    setKey("");
    setRemoveKey(false);
    setRelease(undefined);
    setUpdateId(undefined);
    setMaintenanceKey("");
    setIceServers([]);
    if (!active) return;
    setSaved(undefined);
    setFeedback("");
    const controller = new AbortController();
    const {signal} = controller;
    void request<Settings>(path,{signal}).then(value=>{
      if (!signal.aborted) apply(value);
    },error=>{if (!signal.aborted) setFeedback(error.message);});
    return ()=>controller.abort();
  },[active]);

  useEffect(()=>{
    if(!updateId)return;
    const timer=window.setInterval(()=>{
      void request<ReleaseStatus>(path+"/updates?progress=true").then(next=>{
        setRelease(next);
        if(next.last?.id===updateId || next.progress.phase==="failed"){
          setUpdateId(undefined);
          setFeedback(next.last?.status==="applied"?"信令服务已更新":next.progress.error??"信令更新失败，已恢复原版");
        }
      }).catch(()=>{setFeedback("正在等待信令服务重启…");});
    },3000);
    return ()=>window.clearInterval(timer);
  },[updateId]);

  async function perform(action:()=>Promise<void>) {
    setBusy(true);
    setFeedback("");
    try { await action(); }
    catch(error) { setFeedback(error instanceof Error ? error.message : "操作失败"); }
    finally { setBusy(false); }
  }

  const configured = Boolean(saved?.origin && !saved.readError);
  const savedIce = saved?.iceServers ?? [];
  const iceChanged = iceServers.length !== savedIce.length || iceServers.some((entry,index)=>
    entry.url.trim() !== savedIce[index]?.url || entry.username.trim() !== (savedIce[index]?.username ?? "") || Boolean(entry.credential));
  const dirty = origin.trim() !== (saved?.origin ?? "") || fingerprint.trim() !== (saved?.fingerprint ?? "") ||
    connectAddress.trim() !== (saved?.connectAddress ?? "") || Boolean(key) || removeKey || iceChanged;

  function editIce(index:number, field:keyof IceDraft, value:string) {
    setIceServers(rows=>rows.map((row,i)=>i===index?{...row,credential:"",[field]:value}:row));
  }
  const maskType=revealed?"text":"password";
  return <section className="fed-fields signaling-settings" aria-labelledby="signaling-settings-title">
    <div className="fed-row signaling-settings-heading"><h3 id="signaling-settings-title">信令服务器</h3>
      <button type="button" className="icon-button" title={revealed?"隐藏信令信息":"显示信令信息"}
        aria-label={revealed?"隐藏信令信息":"显示信令信息"} aria-pressed={revealed} onClick={()=>setRevealed(value=>!value)}>
        <WorkspaceIcon name={revealed?"eye":"eyeOff"}/></button></div>
    <label>服务地址<input type={maskType} inputMode="url" autoComplete="off" maxLength={512} placeholder="https://signal.example.com" spellCheck={false} aria-describedby="signaling-address-help"
      value={origin} disabled={!saved||busy} onChange={e=>setOrigin(e.target.value)}/></label>
    <small id="signaling-address-help">公网手机扫码建议使用带受信任证书的 HTTPS 域名。内网或自建信令可填写 HTTPS 域名或 IP，支持自定义端口。</small>
    <label>公钥指纹<input type={maskType} autoComplete="off" placeholder="可粘贴服务器控制台的整行指纹" spellCheck={false}
      aria-describedby="signaling-pin-help" value={fingerprint} disabled={!saved||busy} onChange={e=>setFingerprint(e.target.value)}/></label>
    <small id="signaling-pin-help">IP 地址或自签证书必填。使用系统信任的 HTTPS 域名时可留空。</small>
    <label>直连 IP（可选）<input type={maskType} autoComplete="off" placeholder="如 203.0.113.10" spellCheck={false} maxLength={64}
      aria-describedby="signaling-connect-help" value={connectAddress} disabled={!saved||busy} onChange={e=>setConnectAddress(e.target.value)}/></label>
    <small id="signaling-connect-help">VPN/TUN 返回虚拟 IP 时，可填写信令服务器的实际 IP。仅影响本机出站连接，远程链接和证书校验仍使用服务地址。</small>
    <label>签发密钥（仅生成链接的一端填写）<input type={maskType} maxLength={512} autoComplete="new-password"
      placeholder={saved?.hasSigningKey ? "已保存，留空保留" : "填写信令服务器的签发密钥"}
      value={key} disabled={!saved||busy||removeKey} onChange={e=>setKey(e.target.value)}/></label>
    {saved?.hasSigningKey && <div className="fed-row"><label className="fed-row">
      <input type="checkbox" checked={removeKey} disabled={busy} onChange={e=>setRemoveKey(e.target.checked)}/>移除已保存的密钥</label></div>}
    <details className="fed-ice-options">
    <summary>其他 STUN / TURN 服务器（可选）</summary>
    {iceServers.map((row,index)=>{
      const turn = /^turns?:/i.test(row.url.trim());
      const savedPassword = savedIce.some(server=>server.url === row.url.trim() && server.username === row.username.trim() && server.hasCredential);
      return <fieldset className="fed-ice-server fed-fields" key={index} disabled={busy}>
        <legend>服务器 {index+1}</legend>
        <label>STUN / TURN 地址<input type={maskType} autoComplete="off" value={row.url} maxLength={512} spellCheck={false}
          placeholder="turn:relay.example.com:3478?transport=tcp" onChange={e=>editIce(index,"url",e.target.value)}/></label>
        {turn && <>
          <label>TURN 用户名<input type={maskType} value={row.username} maxLength={512} autoComplete="off"
            onChange={e=>editIce(index,"username",e.target.value)}/></label>
          <label>TURN 密码<input type={maskType} value={row.credential} maxLength={512} autoComplete="new-password"
            placeholder={savedPassword?"已保存，留空保留":undefined} onChange={e=>editIce(index,"credential",e.target.value)}/></label>
        </>}
        <button type="button" className="text-button" onClick={()=>setIceServers(rows=>rows.filter((_,i)=>i!==index))}>移除此服务器</button>
      </fieldset>;
    })}
    <button type="button" className="button" disabled={!saved||busy}
      onClick={()=>setIceServers(rows=>[...rows,{url:"",username:"",credential:""}])}>添加 STUN / TURN 服务器</button>
    </details>
    {saved?.readError && <small role="alert">无法解密已保存的配置，请重新填写。</small>}
    {saved?.bridgeBlockReason === "bridge_missing" && <small>缺少 WebRTC 后台组件。</small>}
    {saved?.bridgeBlockReason === "restart_required" && <small>已找到 WebRTC 后台组件，重启工作台后生效。</small>}
    <div className="fed-row">
      <button type="button" className="button" disabled={!saved||busy||!dirty} onClick={()=>perform(async()=>{
        apply(await request<Settings>(path,{method:"PUT",body:{origin,fingerprint,connectAddress:connectAddress.trim(),signingKey:removeKey?"":key.trim()||null,
          iceServers:iceServers.map(row=>({...row,credential:row.credential||null}))}}));
        setFeedback("已保存信令设置");
      })}>保存信令设置</button>
      <button type="button" className="button" disabled={!configured||dirty||busy} onClick={()=>perform(async()=>{
        setFeedback("正在检查信令连接…");
        const result = await request<{connected:boolean;verifiedBy?:"pin"|"ca";error?:string|null}>("/peers/signaling");
        if (!result.connected) setFeedback(result.error ?? "无法连接信令服务器，请检查配置。");
        else setFeedback((result.verifiedBy ?? (saved?.fingerprint ? "pin" : "ca")) === "pin"
          ? "信令连接成功，公钥指纹已核对" : "信令连接成功，系统证书已核对");
      })}>测试信令连接</button>
    </div>
    <small role="status">{feedback}</small>
    {configured&&!dirty&&<details className="fed-ice-options">
      <summary>信令服务更新 {release?.current&&" · v"+release.current}</summary>
      <label>信令维护密钥<input type={maskType} autoComplete="new-password" maxLength={64} value={maintenanceKey} onChange={e=>setMaintenanceKey(e.target.value)}/></label>
      <button type="button" className="button" disabled={busy||!!updateId} onClick={()=>perform(async()=>{
        setRelease(await request<ReleaseStatus>(path+"/updates",{headers:{"X-FF-Update-Key":maintenanceKey.trim()}}));
      })}>检查信令更新</button>
      {release?.progress.error&&<small role="status">{release.progress.error}</small>}
      {release&&!release.managed&&<small>服务使用支持更新的启动器后可应用更新。</small>}
      {release?.managed&&release?.available&&<>
        <button type="button" className="button" disabled={busy||!!updateId||maintenanceKey.trim().length!==64}
          onClick={async()=>{if(await confirmAction("信令服务会短暂重启，跨内网连接随后自动恢复。确认更新？", {confirmLabel:"更新"}))await perform(async()=>{
            const result=await request<{id:string}>(path+"/updates",{method:"POST",body:{adminKey:maintenanceKey.trim(),version:release.available}});
            setMaintenanceKey("");setUpdateId(result.id);setFeedback("已安排信令更新");
          });}}>更新信令到 v{release.available}</button>
      </>}
    </details>}
  </section>;
}
