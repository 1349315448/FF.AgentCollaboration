import { useEffect, useState, useSyncExternalStore } from "react";
import { request } from "../../services/api";
import { confirmAction } from "../../services/feedback";
import { pageId, remoteWorkbench, fullControlWorkbench } from "../../services/workbenchPage";
import { useWorkbench } from "../../store/workbenchStore";
import { chimeSettings, saveChimes, previewChime, type ChimeKind } from "../../services/notificationChime";
import {autoEnabled,autoKey} from "../../services/voiceDelivery";
import {VoiceMicrophone} from "./VoiceMicrophone";
import {armStandby,briefingEnabled,leaveStandby,saveBriefing,standby,subscribeBriefing} from "../../services/voiceBriefing";
import "./voice.css";

const models={openai:"gpt-realtime-2.1-mini",qwen:"qwen3.5-omni-flash-realtime"};
interface ServiceFields {
  provider:keyof typeof models; model:string; voice:string; endpoint?:string; workspaceId?:string;
  hasKey:boolean; keySuffix?:string; monthlyBudgetHint?:number;
}
interface Profile extends ServiceFields { id:string; name:string }
interface Options extends ServiceFields {
  addressAs?:string;style?:string;tone?:string;
  enabled:boolean; defaultMode:string; silenceHangupSeconds:number; maxCallSeconds:number;
  allowRemoteVoice:boolean; allowedTopicIds:string[];
  profileId:string;profileName:string;profiles?:Profile[];version:string;
  voiceCatalog?:{provider:ServiceFields["provider"];models:string[];choices:{id:string;name:string}[]}[];
}
interface Audit {
  reason?:string;traceId:string; deviceId:string; mode:string; scope:string; toolName:string; outcome:string;
  durationMs:number; timestampUtc:string; targetTopicId?:string; targetRecipientId?:string; confirmCardId?:string;
}
const headers=()=>({"X-FF-View":pageId});
const ghost="ui-button ui-button--ghost ui-button--compact";
const labels:Record<string,string>={voice_map_overview:"查看项目与小组",voice_map_agents:"查询成员",voice_alerts:"查看提醒",
  voice_open_item:"打开聊天内容",voice_open_view:"打开界面",voice_switch_topic:"切换小组",voice_hangup:"挂断",voice_settings:"语音设置",voice_tool:"语音操作",
  unknown_target:"未找到授权目标",ambiguous_target:"存在重名",unsupported_action:"不支持的操作",external_denied:"外协不可用",
  switch_unconfirmed:"未确认切换成功",key_mismatch:"需重新输入密钥",voice_session:"语音通话",executed:"已执行",cancelled:"已取消",expired:"已过期",blocked:"已阻止",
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
      {a.reason&&<div>{labels[a.reason]??a.reason}</div>}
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
  const [dirty,edited]=useState(false),[failed,fail]=useState(false);
  const [picked,pick]=useState(false);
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
  const active=data.profiles?.[0],selected=data.profiles?.find(p=>p.id===data.profileId);
  const voices=data.voiceCatalog?.find(g=>g.provider===data.provider&&g.models.includes(data.model.trim()))?.choices;
  const creating=data.profileId==="new",switching=local&&active&&active.id!==data.profileId;
  const patch=(change:Partial<Options>)=>{set({...data,...change});message("");};
  const edit=(change:Partial<Options>)=>{edited(true);patch(change);};
  async function choose(id:string){
    if(!data||!local||busy||data.profileId===id)return;
    if((dirty||key||clear)&&!await confirmAction("放弃当前配置尚未保存的修改？",{confirmLabel:"放弃修改"}))return;
    const profile=data.profiles?.find(p=>p.id===id);
    const provider=profile?.provider??"openai";
    replace("");remove(false);edited(false);
    patch({profileId:id,profileName:profile?.name??"",provider,model:profile?.model??models[provider],voice:profile?.voice??"",
      endpoint:profile?.endpoint??"",workspaceId:profile?.workspaceId??"",monthlyBudgetHint:profile?.monthlyBudgetHint,
      hasKey:profile?.hasKey??false,keySuffix:profile?.keySuffix});
  }
  async function deleteProfile(){
    if(!data||busy||!local||!selected||!switching)return;
    if(!await confirmAction("删除「"+selected.name+"」及其密钥？此操作不可恢复。",{confirmLabel:"删除配置",danger:true}))return;
    saving(true);fail(false);message("");
    try{
      const path="/voice/settings/profiles/"+encodeURIComponent(selected.id)+"?version="+encodeURIComponent(data.version);
      const next=await request<Options>(path,{method:"DELETE",headers:headers()});
      set(next);replace("");remove(false);edited(false);message("已删除配置");
    }catch(e){fail(true);message((e as Error).message);}finally{saving(false);}
  }
  async function save(){
    if(!data||busy||!local)return;
    const {hasKey,keySuffix,profiles,voiceCatalog,...settings}=data;
    saving(true);fail(false);message("");
    try{
      set(await request<Options>("/voice/settings",{method:"PUT",headers:headers(),body:{...settings,
        allowedTopicIds:settings.allowedTopicIds.filter(id=>topics.some(t=>t.id===id)),apiKey:key||undefined,clearKey:clear}}));
      window.dispatchEvent(new Event("ff:voice-settings"));
      replace("");remove(false);edited(false);message(switching?"已切换，下次通话使用新配置":"已保存语音设置");
    }catch(e){fail(true);message((e as Error).message);}finally{saving(false);}
  }
  return <form className="ui-section" onSubmit={e=>{e.preventDefault();void save();}}>
    <fieldset disabled={!local||busy}>
      <div className="voice-row"><strong>语音助手</strong><label><input type="checkbox" checked={data.enabled}
        onChange={e=>{
          if(e.target.checked&&!picked&&data.version==="initial"&&!data.allowedTopicIds.length){
            pick(true);patch({enabled:true,allowedTopicIds:topics.map(t=>t.id)});
          }else patch({enabled:e.target.checked});
        }}/> 启用</label></div>
      <small>语音发送至所选服务商，可能产生费用。请在安静环境使用。{!local&&"请在主电脑修改。"}</small>
      <div className="voice-profiles">
        <div className="voice-row"><strong>当前使用</strong><span>{active?.name??data.profileName}</span></div>
        {local&&<div className="voice-profile-picker">
          <select aria-label="选择语音配置" value={data.profileId} onChange={e=>void choose(e.target.value)}>
            {data.profiles?.map(p=><option key={p.id} value={p.id}>{p.name} · {p.provider==="qwen"?"通义千问":"OpenAI"}</option>)}
            {creating&&<option value="new">新配置</option>}
          </select>
          <button type="button" className="ui-button ui-button--secondary ui-button--compact" disabled={creating} onClick={()=>void choose("new")}>新增配置</button>
        </div>}
        {switching&&<small>保存后下次通话使用，原配置保留。</small>}
        {switching&&selected&&<div className="voice-row">
          <button type="button" className="text-button voice-remove" onClick={()=>void deleteProfile()}>删除此配置</button>
          {!dirty&&!key&&!clear&&<button className="ui-button ui-button--primary ui-button--compact">切换到此配置</button>}
        </div>}
        {local&&<label>配置名称<input required maxLength={48} value={data.profileName} placeholder="例如：日常、备用"
          onChange={e=>edit({profileName:e.target.value})}/></label>}
      </div>
      <div className="voice-fields">
        <label>服务商<select value={data.provider} onChange={e=>{
          const provider=e.target.value as Options["provider"];replace("");remove(false);
          edit({provider,model:models[provider],voice:"",endpoint:"",workspaceId:""});
        }}><option value="openai">OpenAI</option><option value="qwen">通义千问</option></select></label>
        <label>模型 ID<input required value={data.model} onChange={e=>edit({model:e.target.value,
          voice:e.target.value.trim()===data.model.trim()?data.voice:""})}/></label>
        {data.voiceCatalog&&<label>回复音色<select value={data.voice} disabled={!voices} onChange={e=>edit({voice:e.target.value})}>
          <option value="">模型默认</option>
          {voices?.map(v=><option key={v.id} value={v.id}>{data.provider==="qwen"?v.name+" · "+v.id:v.name}</option>)}
        </select></label>}
        <label>每月预算提示<input type="number" min="0" step="any" placeholder="选填，仅作提示" value={data.monthlyBudgetHint??""}
          onChange={e=>edit({monthlyBudgetHint:e.target.value?Number(e.target.value):undefined})}/></label>
      </div>
      {data.voiceCatalog&&!voices&&<small>此模型暂无可选音色，将使用模型默认音色。</small>}
      <div className="voice-fields">
        {data.provider==="qwen"&&<label>Workspace ID（无代理时必填）<input value={data.workspaceId??""}
          onChange={e=>edit({workspaceId:e.target.value})}/></label>}
        <label>Endpoint（选填）<input value={data.endpoint??""} placeholder={data.provider==="qwen"?"留空自动用北京地域":"默认地址"}
          onChange={e=>edit({endpoint:e.target.value})}/></label>
      </div>
      <label>API Key {data.hasKey?"····"+(data.keySuffix??""):"未配置"}
        <input autoComplete="new-password" type="password" disabled={clear} value={key}
          placeholder={!local?"仅主电脑可修改":data.hasKey?"留空保留本配置的密钥":"输入此配置的密钥"} onChange={e=>{replace(e.target.value);message("");}}/></label>
      {local&&data.hasKey&&<label><input type="checkbox" checked={clear} onChange={e=>{replace("");remove(e.target.checked);}}/> 保存时清空密钥</label>}
      <strong className="voice-shared">称呼与语气 · 所有配置共用</strong>
      <div className="voice-fields">
        <label>称呼<input maxLength={12} placeholder="例如 Boss" value={data.addressAs??""}
          onChange={e=>edit({addressAs:e.target.value})}/></label>
        <label>说话风格<select value={data.style??"concise"} onChange={e=>edit({style:e.target.value})}>
          <option value="concise">干练汇报</option><option value="warm">温和助理</option><option value="light">轻松幽默</option>
        </select></label>
      </div>
      <label className="voice-tone">自定义口吻<input maxLength={80} placeholder="选填，例如先说结果，再说下一步" value={data.tone??""}
        onChange={e=>edit({tone:e.target.value})}/></label>
      <small>只影响语气，不改变授权。修改后无需重填密钥。</small>
      <strong className="voice-shared">通话与权限 · 所有配置共用</strong>
      <div className="voice-fields">
        <label>静音挂断（15–120 秒）<input type="number" required min="15" max="120" value={data.silenceHangupSeconds||""}
          onChange={e=>patch({silenceHangupSeconds:Number(e.target.value)})}/></label>
        <label>单次上限（30–600 秒）<input type="number" required min="30" max="600" value={data.maxCallSeconds||""}
          onChange={e=>patch({maxCallSeconds:Number(e.target.value)})}/></label>
      </div>
      <label><input type="checkbox" checked={data.allowRemoteVoice} onChange={e=>patch({allowRemoteVoice:e.target.checked})}/> 允许已配对的远程全控页使用语音</label>
      <div className="voice-row"><strong>可访问的小组</strong>
        <button type="button" className={ghost} onClick={()=>{pick(true);patch({allowedTopicIds:topics.map(t=>t.id)});}}>全选全部活跃组</button>
      </div>
      <small>首次启用预选当前活跃组。仅授权已勾选的小组，新增小组不会自动加入。切换配置保留勾选。</small>
      {topics.map(t=><label key={t.id}><input type="checkbox" checked={data.allowedTopicIds.includes(t.id)}
        onChange={e=>{pick(true);patch({allowedTopicIds:e.target.checked?[...data.allowedTopicIds,t.id]:data.allowedTopicIds.filter(id=>id!==t.id)});}}/> {t.name} · {t.project}</label>)}
    </fieldset>
    <div className="voice-row"><span>余额未知 · <a href={data.provider==="openai"?"https://platform.openai.com/settings/organization/billing/overview":"https://billing-cost.console.aliyun.com/"} target="_blank" rel="noreferrer">查看账单 ↗</a></span>
    </div>
    <div className="voice-save">
      <span role="status" data-error={failed}>{note}</span>
      {local&&<button className="ui-button ui-button--primary" disabled={busy}>{busy?"正在保存…":switching?"保存并使用":"保存语音设置"}</button>}</div>

  </form>;
}

function Briefing(){
  const enabled=useSyncExternalStore(subscribeBriefing,briefingEnabled);
  const armed=useSyncExternalStore(subscribeBriefing,standby);
  const [error,fail]=useState(""),[busy,wait]=useState(false);
  async function toggle(){
    fail("");
    if(armed){leaveStandby();return;}
    wait(true);
    try{await armStandby();}catch(e){fail((e as Error).message);}
    finally{wait(false);}
  }
  return <section className="ui-section">
    <div className="voice-row"><strong>主动汇报</strong><label><input type="checkbox" checked={enabled} onChange={e=>{
      try{saveBriefing(e.target.checked);fail("");}catch{fail("本设备无法保存汇报偏好");}
    }}/> 本机语音汇报</label></div>
    <small>仅用本机中文语音播报完成、待审批和异常停工。无离线语音时沿用提示音，通话中不播。</small>
    <label><input type="checkbox" checked={armed} disabled={!enabled||busy} onChange={()=>void toggle()}/> 免提在岗 · 仅本页</label>
    <small>先保存下方语音配置。开启时验证麦克风，汇报后听 12 秒。检测到声音会连接所选服务，环境声也可能触发计费。切后台、锁屏或撤权自动退出。</small>
    {error&&<small role="alert">{error}</small>}
  </section>;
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
    <small>仅本设备。限明确单一收件人的简短回执、进度或排期确认。外协、重名、高风险及其他消息仍需手动确认。</small>
    {error&&<span role="alert">无法保存本设备的语音偏好</span>}
  </section>;
}

export function VoiceSettings(){
  const [audit,select]=useState(false);
  return <div className="voice-settings">
    <div className="voice-tabs">{["语音设置","操作记录"].map((title,i)=>
      <button type="button" key={title} className={ghost} aria-pressed={audit===!!i} onClick={()=>select(!!i)}>{title}</button>)}</div>
    {audit?<Records/>:<><VoiceMicrophone/><DeliveryPreference/><Briefing/><Sounds/><Service/></>}
  </div>;
}
