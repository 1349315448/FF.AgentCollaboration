import { useEffect, useState } from "react";
import { PanelLoading } from "../common/PanelLoading";
import { request } from "../../services/api";

interface Preset { id:string; label:string; host:string; port:number; security:string }
interface Configuration { provider:string; enabled:boolean; address:string; host:string; port:number; security:string }
interface Settings { presets:Preset[]; settings:Configuration|null; hasPassword:boolean }
const empty:Configuration = {provider:"qq",enabled:false,address:"",host:"smtp.qq.com",port:465,security:"ssl"};

export function EmailReminderSettings() {
  const [configuration,setConfiguration] = useState<Configuration>(empty);
  const [presets,setPresets] = useState<Preset[]>([]);
  const [password,setPassword] = useState("");
  const [hasPassword,setHasPassword] = useState(false);
  const [notice,setNotice] = useState("");
  const [busy,setBusy] = useState(false);
  const [loaded,setLoaded] = useState(false);
  const [attempt,retry] = useState(0);
  function apply(data:Settings) {
    setConfiguration(data.settings ?? empty);
    setPresets(data.presets);
    setHasPassword(data.hasPassword);
    setPassword("");
  }
  useEffect(()=>{
    const controller=new AbortController();
    request<Settings>("/email",{signal:controller.signal}).then(data=>{
      if(controller.signal.aborted) return;
      apply(data);
      setLoaded(true);
    },error=>{
      if(!controller.signal.aborted) setNotice(error.message);
    });
    return ()=>controller.abort();
  },[attempt]);
  if(!loaded) return <PanelLoading error={notice} retry={()=>{setNotice("");retry(n=>n+1);}}/>;
  async function save() {
    setBusy(true);setNotice("");
    try {
      apply(await request<Settings>("/email",{method:"PUT",body:{...configuration,...(password ? {password} : {})}}));
      setNotice("邮箱设置已保存");
    } catch(error) { setNotice((error as Error).message); }
    finally { setBusy(false); }
  }
  async function test() {
    setBusy(true);setNotice("");
    try {
      const result=await request<{sent:boolean}>("/email/test",{method:"POST",body:{}});
      setNotice(result.sent ? "测试邮件已发送" : "测试邮件未送达，请核对已保存的设置");
    } catch(error) { setNotice((error as Error).message); }
    finally { setBusy(false); }
  }
  const set = <K extends keyof Configuration>(key:K,value:Configuration[K]) =>
    setConfiguration(current=>({...current,[key]:value}));
  return <section>
    <h3>邮件提醒</h3>
    <p>所有工作台页面都关闭或锁定时，才通过邮件提醒。</p>
    <form className="settings-email" onSubmit={event=>{event.preventDefault();void save();}}>
      <label className="ui-field">邮箱类型
        <select value={configuration.provider} onChange={event=>{
          const selected=presets.find(item=>item.id===event.target.value);
          setConfiguration(current=>selected ? {...current,provider:selected.id,host:selected.host,port:selected.port,
            security:selected.security} : {...current,provider:"custom"});
        }}>
          {presets.map(item=><option key={item.id} value={item.id}>{item.label}</option>)}
          <option value="custom">自定义 SMTP</option>
        </select>
      </label>
      <label className="ui-field">邮箱地址<input type="email" required value={configuration.address}
        onChange={event=>set("address",event.target.value)}/></label>
      <label className="ui-field">邮箱授权码<input type="password" autoComplete="new-password"
        placeholder={hasPassword?"已保存，留空保留":""} value={password} onChange={event=>setPassword(event.target.value)}/></label>
      {configuration.provider==="custom" ? <>
        <label className="ui-field">SMTP 主机<input required value={configuration.host} onChange={event=>set("host",event.target.value)}/></label>
        <label className="ui-field">端口<input type="number" min={1} max={65535} required value={configuration.port}
          onChange={event=>set("port",Number(event.target.value))}/></label>
        <label className="ui-field">加密
          <select value={configuration.security} onChange={event=>set("security",event.target.value)}>
            <option value="ssl">SSL / TLS</option><option value="starttls">STARTTLS</option>
            <option value="none">不加密（仅环回测试）</option>
          </select>
        </label>
      </> : <p>{configuration.host}:{configuration.port} · {configuration.security==="ssl"?"SSL / TLS":"STARTTLS"}</p>}
      <label><input type="checkbox" checked={configuration.enabled} onChange={event=>set("enabled",event.target.checked)}/> 启用邮件提醒</label>
      <div className="dialog-actions">
        <button type="button" className="ui-button ui-button--ghost" disabled={busy} onClick={()=>void test()}>发送测试邮件</button>
        <button type="submit" className="ui-button ui-button--primary" disabled={busy}>保存邮件设置</button>
      </div>
    </form>
    <small role="status">{notice}</small>
  </section>;
}
