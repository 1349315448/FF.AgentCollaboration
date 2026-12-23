import { useEffect, useState } from "react";
import { request } from "../../services/api";
import { pageId, remoteWorkbench, fullControlWorkbench } from "../../services/workbenchPage";
import { useWorkbench } from "../../store/workbenchStore";
import { chimeSettings, saveChimes, previewChime, type ChimeKind } from "../../services/notificationChime";
import {autoEnabled,autoKey} from "../../services/voiceDelivery";
import "./voice.css";

const models={openai:"gpt-realtime-2.1-mini",qwen:"qwen3.5-omni-flash-realtime"};
interface Options {
  enabled:boolean; provider:keyof typeof models; model:string; endpoint?:string; workspaceId?:string;
  hasKey:boolean; keySuffix?:string; defaultMode:string; silenceHangupSeconds:number; maxCallSeconds:number;
  monthlyBudgetHint?:number; allowRemoteVoice:boolean; allowedTopicIds:string[];
}
interface Audit {
  traceId:string; deviceId:string; mode:string; scope:string; toolName:string; outcome:string;
  durationMs:number; timestampUtc:string; targetTopicId?:string; targetRecipientId?:string; confirmCardId?:string;
}
const headers=()=>({"X-FF-View":pageId});
const ghost="ui-button ui-button--ghost ui-button--compact";
const labels:Record<string,string>={voice_session:"语音通话",executed:"已执行",cancelled:"已取消",expired:"已过期",blocked:"已阻止",
  quota_exhausted:"额度用尽",rate_limited:"请求过多",error:"失败",voice_status:"查看状态",voice_summary:"小组概况",
  voice_members:"查询成员",voice_prepare_message:"拟定消息",voice_confirm:"确认发送",voice_cancel:"取消发送"};

function Sounds(){
  const [values,set]=useState(chimeSettings),[note,message]=useState("");
  function toggle(k:keyof typeof values){
    const next={...values,[k]:!values[k]};
    try{saveChimes(next);set(next);message("");}catch{message("此浏览器无法保存提示音偏好");}
  }
  return <section className="ui-section">
    <div className="voice-row"><strong>通知提示音</strong><label><input type="checkbox" checked={values.enabled}
      onChange={()=>toggle("enabled")}/> 本设备启用</label></div>
    {([["approval","待审批"],["interrupt","异常停工"],["reply","回复与完成"]] as [ChimeKind,string][]).map(([k,name])=>
      <div className="voice-row" key={k}><label><input type="checkbox" checked={values[k]} disabled={!values.enabled}
        onChange={()=>toggle(k)}/> {name}</label><button className={ghost} type="button" aria-label={"试听"+name}
          onClick={()=>void previewChime(k).then(()=>message(""),e=>message(e.message))}>试听</button></div>)}
    <small>{note||"10 秒内只响一次，通话中静音。提示音偏好立即保存。"}</small>
  </section>;
}

function Records(){
  const [rows,set]=useState<Audit[]>(),[error,fail]=useState(""),[version,reload]=useState(0);
  useEffect(()=>{
    const controller=new AbortController(),{signal}=controller;
    void request<Audit[]>("/voice/audit?limit=100",{headers:headers(),signal})
      .then(data=>{if(!signal.aborted)set(data);}).catch(e=>{if(!signal.aborted)fail(e.message);});
    return ()=>controller.abort();
  },[version]);
  return <section className="ui-section">
    <div className="voice-row"><strong>最近 100 条</strong><button type="button" className={ghost}
      onClick={()=>{set(undefined);fail("");reload(version+1);}}>刷新</button></div>
    <small>仅记录操作信息，不保存音频和转写正文。</small>
    {error||(!rows?"正在读取…":!rows.length?"暂无操作记录":rows.map(a=><details key={a.traceId}>
      <summary>{labels[a.toolName]??a.toolName} · {labels[a.outcome]??a.outcome}
        <small>{new Date(a.timestampUtc).toLocaleString()} · {a.durationMs} ms</small></summary>
      设备 {a.deviceId} · {a.scope} · {a.mode}<br/>工具 {a.toolName}<br/>追踪 ID {a.traceId}
      {a.targetTopicId && <div>小组 {a.targetTopicId}</div>}{a.targetRecipientId && <div>成员 {a.targetRecipientId}</div>}
      {a.confirmCardId && <div>确认卡 {a.confirmCardId}</div>}
    </details>))}
  </section>;
}

function Service(){
  const {snapshot}=useWorkbench();
  const [data,set]=useState<Options>(),[key,replace]=useState(""),[clear,remove]=useState(false);
  const [busy,saving]=useState(false),[note,message]=useState("");
  const local=fullControlWorkbench&&!remoteWorkbench;
  useEffect(()=>{
    const c=new AbortController();
    const hide=()=>{if(document.hidden)replace("");};
    document.addEventListener("visibilitychange",hide);
    void request<Options>("/voice/settings",{headers:headers(),signal:c.signal})
      .then(v=>{if(!c.signal.aborted)set(v);}).catch(e=>{if(!c.signal.aborted)message(e.message);});
    return ()=>{document.removeEventListener("visibilitychange",hide);c.abort();};
  },[]);
  if(!data)return <p role="status">{note||"正在读取语音设置…"}</p>;
  const topics=snapshot?.topics.filter(t=>t.status==="active")??[];
  const patch=(change:Partial<Options>)=>{set({...data,...change});message("");};
  async function save(){
    if(!data||busy||!local)return;
    const {hasKey,keySuffix,...settings}=data;
    saving(true);replace("");message("");
    try{
      set(await request<Options>("/voice/settings",{method:"PUT",headers:headers(),body:{...settings,
        allowedTopicIds:settings.allowedTopicIds.filter(id=>topics.some(t=>t.id===id)),apiKey:key||undefined,clearKey:clear}}));
      window.dispatchEvent(new Event("ff:voice-settings"));
      remove(false);message("已保存语音设置");
    }catch(e){message((e as Error).message);}finally{saving(false);}
  }
  return <form className="ui-section" onSubmit={e=>{e.preventDefault();void save();}}>
    <fieldset disabled={!local||busy}>
      <div className="voice-row"><strong>语音助手</strong><label><input type="checkbox" checked={data.enabled}
        onChange={e=>patch({enabled:e.target.checked})}/> 启用</label></div>
      <small>语音发送至所选服务商，可能产生费用。请在安静环境使用。{!local&&"请在主电脑修改。"}</small>
      <div className="voice-fields">
        <label>服务商<select value={data.provider} onChange={e=>{
          const provider=e.target.value as Options["provider"];replace("");remove(false);
          patch({provider,model:models[provider],endpoint:"",workspaceId:""});
        }}><option value="openai">OpenAI</option><option value="qwen">通义千问</option></select></label>
        <label>模型 ID<input required value={data.model} onChange={e=>patch({model:e.target.value})}/></label>
        <label>Endpoint（选填）<input value={data.endpoint??""} placeholder="默认地址" onChange={e=>patch({endpoint:e.target.value})}/></label>
        <label>Workspace ID（选填）<input value={data.workspaceId??""} onChange={e=>patch({workspaceId:e.target.value})}/></label>
      </div>
      <label>API Key {data.hasKey?"····"+(data.keySuffix??""):"未配置"}
        <input autoComplete="new-password" type="password" disabled={clear} value={key}
          placeholder={local?"输入新密钥替换，留空保留":"仅主电脑可修改"} onChange={e=>replace(e.target.value)}/></label>
      {local&&data.hasKey&&<label><input type="checkbox" checked={clear} onChange={e=>{replace("");remove(e.target.checked);}}/> 保存时清空密钥</label>}
      <div className="voice-fields">
        <label>每月预算提示<input type="number" min="0" step="any" placeholder="选填，仅作提示" value={data.monthlyBudgetHint??""}
          onChange={e=>patch({monthlyBudgetHint:e.target.value?Number(e.target.value):undefined})}/></label>
        <label>静音挂断（15–120 秒）<input type="number" required min="15" max="120" value={data.silenceHangupSeconds||""}
          onChange={e=>patch({silenceHangupSeconds:Number(e.target.value)})}/></label>
        <label>单次上限（30–600 秒）<input type="number" required min="30" max="600" value={data.maxCallSeconds||""}
          onChange={e=>patch({maxCallSeconds:Number(e.target.value)})}/></label>
      </div>
      <label><input type="checkbox" checked={data.allowRemoteVoice} onChange={e=>patch({allowRemoteVoice:e.target.checked})}/> 允许已配对的远程全控页使用语音</label>
      <strong>可访问的小组</strong><small>未勾选的小组不可访问。发送消息仍需逐次确认。</small>
      {topics.map(t=><label key={t.id}><input type="checkbox" checked={data.allowedTopicIds.includes(t.id)}
        onChange={e=>patch({allowedTopicIds:e.target.checked?[...data.allowedTopicIds,t.id]:data.allowedTopicIds.filter(id=>id!==t.id)})}/> {t.name} · {t.project}</label>)}
    </fieldset>
    <div className="voice-row"><span>余额未知 · <a href={data.provider==="openai"?"https://platform.openai.com/settings/organization/billing/overview":"https://billing-cost.console.aliyun.com/"} target="_blank" rel="noreferrer">查看账单 ↗</a></span>
      {local&&<button className="ui-button ui-button--primary" disabled={busy}>保存语音设置</button>}</div>
    <span role="status">{note}</span>
  </form>;
}

function DeliveryPreference(){
  const [enabled,set]=useState(autoEnabled),[error,fail]=useState(false);
  return <section className="ui-section">
    <label><input type="checkbox" checked={enabled} onChange={e=>{
      const value=e.target.checked;
      try{
        localStorage.setItem(autoKey,String(value));set(value);fail(false);
        window.dispatchEvent(new Event("ff:voice-preference"));
      }catch{fail(true);}
    }}/> 免点击自动发送（3 秒可撤回）</label>
    <small>仅本设备。限明确单一收件人的简短回执、进度或排期确认。重名、高风险及其他消息仍需手动确认。</small>
    {error&&<span role="alert">无法保存本设备的语音偏好</span>}
  </section>;
}

export function VoiceSettings(){
  const [audit,select]=useState(false);
  return <div className="voice-settings">
    <div className="voice-tabs">{["语音设置","操作记录"].map((title,i)=>
      <button type="button" key={title} className={ghost} aria-pressed={audit===!!i} onClick={()=>select(!!i)}>{title}</button>)}</div>
    {audit?<Records/>:<><DeliveryPreference/><Sounds/><Service/></>}
  </div>;
}
