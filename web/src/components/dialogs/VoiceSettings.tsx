import { voiceSettingsChanged } from "../../store/voiceActivity";
import {SettingsTabs} from "./SettingsTabs";
import { useEffect, useState } from "react";
import { request } from "../../services/api";
import { confirmAction } from "../../services/feedback";
import { pageId, remoteWorkbench, fullControlWorkbench } from "../../services/workbenchPage";
import { useWorkbench } from "../../store/workbenchStore";
import { chimeSettings, saveChimes, previewChime, type ChimeKind } from "../../services/notificationChime";

import {VoiceMicrophone} from "./VoiceMicrophone";
import "./voice.css";

const models={openai:"gpt-audio-mini",qwen:"qwen3.8-omni-flash"};
interface ServiceFields {
  provider:keyof typeof models; model:string; endpoint?:string; asrEndpoint?:string; workspaceId?:string;
  hasKey:boolean; keySuffix?:string; monthlyBudgetHint?:number;
}
interface Profile extends ServiceFields { id:string; name:string }
interface Options extends ServiceFields {
  addressAs?:string;style?:string;tone?:string;duplexMode?:"stream"|"realtime";
  enabled:boolean; dictationEnabled:boolean; defaultMode:string; silenceHangupSeconds:number; maxCallSeconds:number;
  allowRemoteVoice:boolean; allowedTopicIds:string[];
  profileId:string;profileName:string;profiles?:Profile[];version:string;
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
  voice_step:"指令步骤",pending_recipient:"待补收件人",voice_members:"查询成员",voice_prepare_message:"拟定消息",voice_confirm:"确认发送",voice_cancel:"取消发送"};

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
  const [clearing,setClearing]=useState(false);
  async function clear(){
    if(clearing||!await confirmAction("清空主电脑全部语音操作记录？此操作无法撤销。",{confirmLabel:"清空"}))return;
    setClearing(true);
    try{
      await request("/voice/audit",{method:"DELETE",headers:headers()});
      fail("");set([]);reload(v=>v+1);
    }catch(e){fail((e as Error).message);}finally{setClearing(false);}
  }
  const [rows,set]=useState<Audit[]>(),[error,fail]=useState(""),[version,reload]=useState(0);
  useEffect(()=>{
    const controller=new AbortController(),{signal}=controller;
    void request<Audit[]>("/voice/audit?limit=100",{headers:headers(),signal})
      .then(data=>{if(!signal.aborted)set(data);}).catch(e=>{if(!signal.aborted)fail(e.message);});
    return ()=>controller.abort();
  },[version]);
  return <section className="ui-section voice-history">
    <div className="voice-row"><strong>最近 100 条</strong><div className="voice-log-actions"><button type="button" className={ghost}
      onClick={()=>{set(undefined);fail("");reload(version+1);}}>刷新</button>
      {!remoteWorkbench&&fullControlWorkbench&&<button type="button" className={ghost} disabled={clearing||!rows?.length} onClick={()=>void clear()}>清空本地日志</button>}</div></div>
    <small>仅记录操作信息，不保存音频和转写正文。</small>
    {error||(!rows?"正在读取…":!rows.length?"暂无操作记录":rows.map(a=><details key={a.traceId}>
      <summary><span>{labels[a.toolName]??a.toolName}</span>
        <span className="voice-outcome">{a.toolName==="voice_step"?"已记录":a.reason==="pending_recipient"?labels.pending_recipient:labels[a.outcome]??a.outcome}</span>
        <small>{new Date(a.timestampUtc).toLocaleString()} · <span>{a.durationMs} ms</span></small></summary>
      {a.reason&&a.reason!=="pending_recipient"&&<div>{labels[a.reason]??a.reason}</div>}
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
  const creating=data.profileId==="new",switching=local&&active&&active.id!==data.profileId;
  const patch=(change:Partial<Options>)=>{set({...data,...change});message("");};
  const edit=(change:Partial<Options>)=>{edited(true);patch(change);};
  async function choose(id:string){
    if(!data||!local||busy||data.profileId===id)return;
    if((dirty||key||clear)&&!await confirmAction("放弃当前配置尚未保存的修改？",{confirmLabel:"放弃修改"}))return;
    const profile=data.profiles?.find(p=>p.id===id);
    const provider=profile?.provider??"openai";
    replace("");remove(false);edited(false);
    patch({profileId:id,profileName:profile?.name??"",provider,model:profile?.model??models[provider],
      asrEndpoint:profile?.asrEndpoint??"",endpoint:profile?.endpoint??"",workspaceId:profile?.workspaceId??"",monthlyBudgetHint:profile?.monthlyBudgetHint,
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
    const {hasKey,keySuffix,profiles,...settings}=data;
    saving(true);fail(false);message("");
    try{
      set(await request<Options>("/voice/settings",{method:"PUT",headers:headers(),body:{...settings,
        allowedTopicIds:settings.allowedTopicIds.filter(id=>topics.some(t=>t.id===id)),apiKey:key||undefined,clearKey:clear}}));
      voiceSettingsChanged.publish();
      replace("");remove(false);edited(false);message(switching?"已切换，下次通话使用新配置":"已保存语音设置");
    }catch(e){fail(true);message((e as Error).message);}finally{saving(false);}
  }
  return <form className="ui-section" onSubmit={e=>{e.preventDefault();void save();}}>
    <fieldset disabled={!local||busy}>
      {(["enabled","dictationEnabled"] as const).map(key=>
        <div className="voice-row" key={key}><strong>{key==="enabled"?"语音助手":"语音输入"}</strong>
        <label><input type="checkbox" checked={data[key]} aria-label={key==="enabled"?"启用语音助手":"启用语音输入"}
        onChange={e=>{
          if(e.target.checked&&!picked&&data.version==="initial"&&!data.allowedTopicIds.length){
            pick(true);patch({[key]:true,allowedTopicIds:topics.map(t=>t.id)});
          }else patch({[key]:e.target.checked});
        }}/> 启用</label></div>)}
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
          edit({provider,model:models[provider],endpoint:"",asrEndpoint:"",workspaceId:""});
        }}><option value="openai">OpenAI</option><option value="qwen">通义千问</option></select></label>
        <label>模型 ID<input required value={data.model} onChange={e=>edit({model:e.target.value})}/></label>
        <label>每月预算提示<input type="number" min="0" step="any" placeholder="选填，仅作提示" value={data.monthlyBudgetHint??""}
          onChange={e=>edit({monthlyBudgetHint:e.target.value?Number(e.target.value):undefined})}/></label>
      </div>
      <div className="voice-fields">
        {data.provider==="qwen"&&<label>Workspace ID（无代理时必填）<input value={data.workspaceId??""}
          onChange={e=>edit({workspaceId:e.target.value})}/></label>}
        <label>Endpoint（HTTPS 完整地址，选填）<input value={data.endpoint??""} placeholder={data.provider==="qwen"?"留空自动用北京地域":"默认地址"}
          onChange={e=>edit({endpoint:e.target.value,asrEndpoint:e.target.value?data.asrEndpoint:""})}/></label>
      </div>
      {data.endpoint&&<label>实时听写地址（同源 WSS）
        <input value={data.asrEndpoint??""} placeholder="自定义线路需填写，不含查询参数"
          onChange={e=>edit({asrEndpoint:e.target.value})}/></label>}
      <small>按住麦克风说话，松开只填入文字。{data.provider==="qwen"?"百炼使用 qwen3-asr-flash-realtime。选 qwen3.8-flash 时，空格指令先转写再分析文字。":"OpenAI 使用 gpt-live-transcribe。"} 点波形或按空格启动连续助手，符合条件的草稿可另说「确认发送」。</small>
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
        <label>通话通道<select value={data.duplexMode??"stream"} onChange={e=>edit({duplexMode:e.target.value as "stream"|"realtime"})}>
          <option value="stream">流式回合（默认 · 省钱）</option>
          <option value="realtime">Realtime 全双工（可选 · 音频计费）</option>
        </select></label>
        <label>静音挂断（15–120 秒）<input type="number" required min="15" max="120" value={data.silenceHangupSeconds||""}
          onChange={e=>patch({silenceHangupSeconds:Number(e.target.value)})}/></label>
        <label>单次上限（30–600 秒）<input type="number" required min="30" max="600" value={data.maxCallSeconds||""}
          onChange={e=>patch({maxCallSeconds:Number(e.target.value)})}/></label>
      </div>
      <small>仅 PC 端支持语音助手（流式模式边收边显并缩短断句等待；Realtime 需对应模型且按音频计费更高）。手机端仅保留麦克风语音输入。</small>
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


export function VoiceSettings(){
  const [tab,select]=useState(0);
  return <div className="voice-settings">
    <SettingsTabs label="语音助手" titles={["语音设置","操作记录"]} index={tab} onSelect={select}>
      <>{tab===0&&<VoiceMicrophone/>}<Sounds/><Service/></>
      {tab===1&&<Records/>}
    </SettingsTabs>
  </div>;
}
