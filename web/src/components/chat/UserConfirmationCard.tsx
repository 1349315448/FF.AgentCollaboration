import { openInspectorView } from "../../store/layoutActivity";
import { PreviewLink } from "../inspector/PreviewLink";
import { ActionProgress } from "./ActionProgress";
import { Fragment, useEffect, useRef, useState } from "react";
import { request } from "../../services/api";
import { copyText } from "../../services/clipboard";
import { LazyMarkdownBody } from "../inspector/LazyMarkdownBody";
import { SecretFileField } from "../common/SecretFileField";
import { SecretValueInput } from "../common/SecretValueInput";
import { secretFileSize,secretUpload } from "../../services/secrets";
import { scheduleTime } from "../../services/schedules";
import { findWebLinks } from "../../services/webLinks";
import { confirmationStatus, type UserConfirmation } from "./chatModel";

function LinkText({text}:{text:string}) {
  // Always show the actual destination on an approval, even for a labelled link.
  let end=0;
  const parts=findWebLinks(text).map(link=>{
    const before=text.slice(end,link.start);
    end=link.start+link.text.length;
    return <Fragment key={link.start}>{before}{link.label && link.label+" "}
      <PreviewLink href={link.href}>{link.href}</PreviewLink></Fragment>;
  });
  return <>{parts}{text.slice(end)}</>;
}

function callTarget(card:UserConfirmation){
  const fields=card.request.fields??[];
  const project=card.project?.split(/[\\/]/).filter(Boolean).at(-1);
  const target=fields.filter(f=>!f.role&&!["插件","工具","窗口","有效期"].includes(f.label)).map(f=>f.value);
  const params=fields.find(f=>f.role==="arguments")?.value;
  if(params){
    try{
      const values=JSON.parse(params);
      for(const key of ["target","action","version","repository","repo","path","file","item","mode","dryRun"]){
        if(["string","boolean","number"].includes(typeof values[key])) target.push(key+"="+values[key]);
      }
    }catch{ /* Redacted parameters are shown verbatim in the disclosure. */ }
  }
  return [project,fields.find(f=>f.label==="窗口")?.value,...target].filter(Boolean).join(" · ");
}

export function projectPreview(card:UserConfirmation) {
  const path=card.request.operation?.projectFile;
  if(card.request.kind!=="plugin_call" || !card.project || !path || /[:\\]/.test(path) ||
     path.split("/").some(part=>!part || part==="." || part==="..")) return;
  return path;
}

export function UserConfirmationCard({topic, confirmation, notice, onCustomReply, locked=false,reviewOnly=false}:{ onCustomReply?:()=>void;locked?:boolean;reviewOnly?:boolean;
  topic:string; confirmation:UserConfirmation; notice:(message:string)=>void;
}) {
  const [card,setCard]=useState(confirmation);
  const [busy,setBusy]=useState(false);
  const [file,setFile]=useState<File|null>(null);
  const [showSecret,setShowSecret]=useState(false);
  const secretInput=useRef<HTMLInputElement>(null);
  useEffect(()=>{setCard(confirmation);if(confirmation.status!=="pending") setShowSecret(false);},[confirmation]);
  const {request:action,result}=card;
  const secretCard=action.kind==="secret_create";
  const scheduleCard=action.kind==="schedule_create";
  const pluginCard=action.kind.startsWith("plugin_");
  const flow=action.kind==="plugin_call"&&action.fields?.some(f=>f.role==="step");
  const compact=action.kind==="plugin_call"&&!!action.fields?.length;
  const plan=action.operation?.tool==="action_plan"&&!action.pluginId;
  const rememberPluginCall=action.kind==="plugin_call" && action.canRemember===true;
  const pluginCommands=action.plugin?.commands;
  const pluginReadiness=result?.plugin ?? action.plugin;
  const fileCard=action.secretKind==="file";
  const route=`/topics/${topic}/confirmations/${card.id}`;
  async function decide(decision:"confirm"|"reject"|"choose",choiceId?:string,remember?:boolean) {
    setBusy(true);
    try {
      setCard(await request<UserConfirmation>(route+"/decide",{
        method:"POST",body:{decision,choiceId,...(remember?{remember:true}:{})}
      }));
    } catch (error) { notice((error as Error).message); }
    finally { setBusy(false); }
  }
  async function decideSecret(decision:"save"|"reject") {
    const field=secretInput.current;
    setBusy(true);
    try {
      setCard(await request<UserConfirmation>(route+"/secret",{
        method:"POST",body:secretUpload({decision,value:decision==="save"&&!fileCard?field?.value:undefined},
          decision==="save"&&fileCard?file:null)
      }));
    } catch(error) {notice((error as Error).message);}
    finally {if(field) {field.value="";field.setCustomValidity("");}setFile(null);setShowSecret(false);setBusy(false);}
  }
  const preview=projectPreview(card);
  const working=locked || card.status==="running" || busy;
  return <section className="chat-confirmation" data-compact={compact||undefined} aria-label={action.title} aria-busy={working}>
    {!flow&&<div className="chat-confirmation-heading">
      <strong>{compact?(action.operation?.tool??action.title):action.title}</strong>
      <span role="status" data-status={card.status}>{busy && card.status==="pending" ? "处理中…" : confirmationStatus(card)}</span>
    </div>}
    {!compact&&<p><LinkText text={action.summary}/></p>}
    {secretCard && <dl><dt>名称</dt><dd><code>{action.secretName}</code></dd><dt>范围</dt><dd>{action.secretScope==="global"?"全局":"当前项目"}</dd>
      <dt>类型</dt><dd>{fileCard?"文件":"文本"}</dd></dl>}
    {preview && <button type="button" className="text-button" onClick={()=>card.project&&openInspectorView({kind:"file",project:card.project,path:preview})}>查看文件 · {preview.split("/").at(-1)}</button>}
    {action.details && !scheduleCard && <LazyMarkdownBody content={action.details}/>}
    {flow&&<ActionProgress card={card} route={route} notice={notice} interactive={!reviewOnly&&!locked}/>}
    {compact&&!flow&&<>
      <p className="flow-focus">{action.pluginId} · {callTarget(card)}</p>
      {action.operation?.review&&!action.riskNote&&<p className="chat-confirmation-risk">可能变更数据或服务，请核对目标和参数</p>}
      <details><summary aria-label="参数与授权详情">详情</summary><p>{action.summary}</p>
        {action.fields?.map((f,i)=><p key={i}>{f.label} · {f.value}</p>)}
      </details>
    </>}
    {!compact&&!!action.fields?.length && <dl>
      {action.fields.map((field,index)=><Fragment key={index}>
        <dt>{field.label}</dt><dd>{field.code ? <code>{field.value}</code> : <LinkText text={field.value}/>}</dd>
      </Fragment>)}
    </dl>}
    {!!pluginCommands?.length && <details className="chat-plugin-commands" open>
      <summary>MCP 命令与参数</summary>
      {pluginCommands.map(({name,command,args})=><div key={name}>
        <strong>{name}</strong>
        <pre>{JSON.stringify([command,...args],null,2)}</pre>
      </div>)}
    </details>}
    {scheduleCard && action.details && <div className="chat-confirmation-command"><pre>{action.details}</pre></div>}
    {action.workingDirectory && <dl><dt>工作目录</dt><dd>{action.workingDirectory}</dd></dl>}
    {action.command && <div className="chat-confirmation-command">
      <pre>{action.command}</pre>
      <button type="button" className="text-button" onClick={()=>void copyText(action.command!).then(()=>notice("已复制命令"),error=>notice(error.message))}>复制命令</button>
    </div>}
    {action.riskNote && <p className="chat-confirmation-risk">{action.riskNote}</p>}
    {result && !(flow&&card.status==="running") && <div className="chat-confirmation-result">
      <p>{result.summary}{!flow&&result.exitCode!=null && ` · 退出码 ${result.exitCode}`}</p>
      {action.kind==="plugin_grant" && card.status==="completed" && result.plugin?.ready && <p className="chat-confirmation-hint">目标 Agent 现在可以通过工作台调用插件工具。</p>}
      {result.manifestPath && <dl>
        <dt>更新清单</dt><dd>{result.manifestPath}</dd>
        <dt>清单 SHA-256</dt><dd><code>{result.manifestSha256}</code></dd>
      </dl>}
      {result.secret?.fileName && <dl><dt>文件</dt><dd>{result.secret.fileName} · {secretFileSize(result.secret.byteSize??0)}</dd></dl>}
      {result.schedule?.nextRunUtc!=null && <dl><dt>下次触发</dt><dd>{scheduleTime(result.schedule.nextRunUtc)}（浏览器时区）</dd></dl>}
      {result.output && <details><summary>查看输出摘要</summary><pre>{result.output}</pre></details>}
    </div>}
    {(!!pluginReadiness?.missingSecrets?.length || !!pluginReadiness?.missingEnv?.length) && <dl>
      {!!pluginReadiness.missingSecrets?.length && <><dt>待补密钥</dt><dd>{pluginReadiness.missingSecrets.join("、")}</dd></>}
      {!!pluginReadiness.missingEnv?.length && <><dt>待补环境</dt><dd>{pluginReadiness.missingEnv.join("、")}</dd></>}
    </dl>}
    {!reviewOnly && card.status==="pending" && (card.canDecide ? secretCard ? <form className="secret-form" autoComplete="off" onSubmit={event=>{
      event.preventDefault();void decideSecret("save");
    }}>
      {fileCard ? <SecretFileField input={secretInput} file={file} update={setFile} required disabled={working}/> :
        <SecretValueInput inputRef={secretInput} required disabled={working} revealed={showSecret} onRevealedChange={setShowSecret}
          placeholder="输入密钥内容（仅显示本次输入）"/>}
      <div className="chat-confirmation-actions">
        <button type="button" className="ui-button ui-button--ghost ui-button--compact" disabled={working} onClick={()=>void decideSecret("reject")}>{action.rejectLabel}</button>
        <button className="ui-button ui-button--primary ui-button--compact" disabled={working}>{action.confirmLabel}</button>
      </div>
    </form> : <>
      {flow ? <p className="chat-confirmation-hint">{plan?(rememberPluginCall?"仅本窗口相同配置与目标 · 不回滚":"仅本次 · 不回滚"):"不含部署 · 已生效操作不回滚"}</p> :
        rememberPluginCall && <p className="chat-confirmation-hint">限本窗口及配置 · 参数可变，可能写入或删除</p>}
      <div className="chat-confirmation-actions">
      {action.choices?.length && onCustomReply ? <button type="button" className="ui-button ui-button--ghost ui-button--compact"
          disabled={working} onClick={onCustomReply}>自定义回复</button> : null}
      {action.choices?.length ? action.choices.map(choice=><button key={choice.id} type="button"
        className={`ui-button ui-button--compact ui-button--${choice.style==="default" || !choice.style ? "ghost" : choice.style}`}
        disabled={working} onClick={()=>void decide("choose",choice.id)}>{choice.label}</button>) : rememberPluginCall ? <>
        <button type="button" className="ui-button ui-button--ghost ui-button--compact" disabled={working} onClick={()=>void decide("reject")}>拒绝</button>
        <button type="button" className="ui-button ui-button--compact" disabled={working} onClick={()=>void decide("confirm")}>仅允许本次</button>
        <button type="button" className="ui-button ui-button--primary ui-button--compact" disabled={working} onClick={()=>void decide("confirm",undefined,true)}>{plan?"始终允许这些目标":"始终允许此工具"}</button>
      </> : <>
        <button type="button" className="ui-button ui-button--ghost ui-button--compact" disabled={working} onClick={()=>void decide("reject")}>{action.rejectLabel}</button>
        <button type="button" className="ui-button ui-button--primary ui-button--compact" disabled={working} onClick={()=>void decide("confirm")}>{action.confirmLabel}</button>
      </>}
    </div></> : <p>{secretCard?"请在本机或已绑定的远程工作台填写密钥":scheduleCard||pluginCard?"请在本机或已绑定的远程工作台确认":"请在本机工作台确认"}</p>)}
  </section>;
}
