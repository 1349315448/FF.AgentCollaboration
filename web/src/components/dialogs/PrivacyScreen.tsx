import { useState } from "react";
import { request } from "../../services/api";

export function PrivacyScreen() {
  const [code,setCode]=useState("");
  const [busy,setBusy]=useState(false);
  const [notice,setNotice]=useState("");
  async function unlock() {
    setBusy(true);setNotice("");
    try { await request("/access/privacy/unlock",{method:"POST",body:{code}}); }
    catch(error) {setCode("");setNotice((error as Error).message);}
    finally {setBusy(false);}
  }
  return <main className="privacy-screen" aria-labelledby="privacy-heading">
    <form className="privacy-form" onSubmit={event=>{event.preventDefault();void unlock();}}>
      <img src="/platform-mark.svg" width={42} height={42} alt="" />
      <h1 id="privacy-heading">本机界面已锁定</h1>
      <p>远程办公进行中</p>
      <label className="ui-field">锁屏码<input type="password" autoComplete="current-password" value={code}
        onChange={event=>setCode(event.target.value)} autoFocus required/></label>
      <button type="submit" className="ui-button ui-button--primary" disabled={busy}>解锁</button>
      <small role="status">{notice}</small>
    </form>
  </main>;
}
