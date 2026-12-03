import { useEffect, useState } from "react";
import { request } from "../../services/api";
import { copyText } from "../../services/clipboard";
import { MarkdownBody } from "../inspector/MarkdownBody";
import { confirmationStatus, type UserConfirmation } from "./chatModel";

export function UserConfirmationCard({topic, confirmation, notice}:{
  topic:string; confirmation:UserConfirmation; notice:(message:string)=>void;
}) {
  const [card,setCard]=useState(confirmation);
  const [busy,setBusy]=useState(false);
  useEffect(()=>setCard(confirmation),[confirmation]);
  const {request:action,result}=card;
  async function decide(decision:"confirm"|"reject") {
    setBusy(true);
    try {
      setCard(await request<UserConfirmation>(`/topics/${topic}/confirmations/${card.id}/decide`,{
        method:"POST",body:{decision}
      }));
    } catch (error) { notice((error as Error).message); }
    finally { setBusy(false); }
  }
  const working=card.status==="running" || busy;
  return <section className="chat-confirmation" aria-label={action.title} aria-busy={working}>
    <div className="chat-confirmation-heading">
      <strong>{action.title}</strong>
      <span role="status" data-status={card.status}>{busy && card.status==="pending" ? "处理中…" : confirmationStatus(card)}</span>
    </div>
    <p>{action.summary}</p>
    {action.details && <MarkdownBody content={action.details}/>}
    {action.kind==="release_sign" && <dl>
      {action.version && <><dt>版本</dt><dd>{action.version}</dd></>}
      <dt>待签文件</dt><dd>{action.payloadPath}</dd>
      <dt>文件 SHA-256</dt><dd><code>{action.expectedSha256}</code></dd>
      <dt>公钥指纹</dt><dd><code>{action.trustAnchorSha256}</code></dd>
      <dt>CNG 密钥</dt><dd>{action.keyName}</dd>
    </dl>}
    {action.workingDirectory && <dl><dt>工作目录</dt><dd>{action.workingDirectory}</dd></dl>}
    {action.command && <div className="chat-confirmation-command">
      <pre>{action.command}</pre>
      <button type="button" className="text-button" onClick={()=>void copyText(action.command!).then(()=>notice("已复制命令"),error=>notice(error.message))}>复制命令</button>
    </div>}
    {action.riskNote && <p className="chat-confirmation-risk">{action.riskNote}</p>}
    {result && <div className="chat-confirmation-result">
      <p>{result.summary}{result.exitCode!=null && ` · 退出码 ${result.exitCode}`}</p>
      {result.manifestPath && <dl>
        <dt>更新清单</dt><dd>{result.manifestPath}</dd>
        <dt>清单 SHA-256</dt><dd><code>{result.manifestSha256}</code></dd>
      </dl>}
      {result.output && <details><summary>查看输出摘要</summary><pre>{result.output}</pre></details>}
    </div>}
    {card.status==="pending" && (card.canDecide ? <div className="chat-confirmation-actions">
      <button type="button" className="ui-button ui-button--ghost ui-button--compact" disabled={working} onClick={()=>void decide("reject")}>{action.rejectLabel}</button>
      <button type="button" className="ui-button ui-button--primary ui-button--compact" disabled={working} onClick={()=>void decide("confirm")}>{action.confirmLabel}</button>
    </div> : <p>请在本机工作台确认</p>)}
  </section>;
}
