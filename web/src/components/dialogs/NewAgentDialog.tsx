import { cardHint } from "../../services/approvalChoices";
import { resetNewAgent } from "../../store/agentActivity";
import { useEffect, useRef, useState, type FormEvent } from "react";
import { engineNames, installGuides, traeAccountNotice } from "../../services/engines";
import { request } from "../../services/api";
import { navigation } from "../../services/navigation";
import { openGroupCollaboration, parseGroupShare } from "../../services/permanentGroups";

export function NewAgentDialog() {
  const dialog=useRef<HTMLDialogElement>(null);
  const [external,setExternal]=useState(false);
  const [feedback,setFeedback]=useState("");
  const [sending,setSending]=useState(false);
  useEffect(()=>{
    return resetNewAgent.bind(form=>{
      if(form!==dialog.current)return false;
      setExternal(false);setFeedback("");
      return true;
    });
  },[]);
  async function apply(event:FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (sending) return;
    const form=new FormData(event.currentTarget);
    const topicId=dialog.current?.dataset.topic;
    const link=String(form.get("link")??"").trim();
    if (!topicId || !link) {setFeedback("请粘贴分享链接。");return;}
    setSending(true);
    setFeedback("");
    try {
      if (parseGroupShare(link)) {
        dialog.current?.close();
        openGroupCollaboration(undefined,"external",undefined,{topicId,action:"join",link});
        return;
      }
      await request("/peers/remotes",{method:"POST",body:{topicId,link,purpose:"协作接入"}});
      dialog.current?.close();
      await navigation.switchTopic(topicId);
    } catch(error) {setFeedback((error as Error).message);}
    finally {setSending(false);}
  }
  return (
    <><dialog id="new-dialog" ref={dialog} aria-labelledby="new-title">
        <header className="dialog-header"><h2 id="new-title">添加 Agent</h2><button type="button" className="icon-button" data-close="" aria-label="关闭">×</button></header>
      <nav className="new-agent-tabs" aria-label="Agent 类型">
        <button type="button" aria-pressed={!external} onClick={()=>setExternal(false)}>本地 Agent</button>
        <button type="button" aria-pressed={external} onClick={()=>setExternal(true)}>协作 Agent</button>
      </nav>
      <form id="new-form" hidden={external}>
        <div className="dialog-body">
          <div className="field-pair">
            <label className="field"><span><span className="required">*必填</span> 窗口别名</span>
              <input id="agent-name" type="text" maxLength={40} placeholder="例如 后端GPT" required ref={input => { if (input) input.autofocus = true; }} />
            </label>
            <label className="field"><span>身份 / 职责描述（选填）</span><input id="agent-role" maxLength={200} placeholder="例如：负责接口开发与联调" /></label>
          </div>
          <div className="field">
            <span id="new-project-label"><span className="required">*必填</span> 项目文件夹</span>
            <button className="select-project" id="agent-project" type="button" aria-labelledby="new-project-label agent-project-name">
              <span className="folder-icon" aria-hidden="true"></span>
              <span className="selected-folder"><strong id="agent-project-name"></strong><span id="agent-project-path"></span></span>
              <span className="change-label">更改</span>
            </button>
          </div>
          <div className="field-pair">
            <label className="field"><span>任务工作区</span><select id="agent-workspace"><option value="">项目目录</option></select></label>
            <div className="field">
              <label htmlFor="new-workspace-name">新建隔离工作区</label>
              <div className="field-actions"><input id="new-workspace-name" maxLength={70} placeholder="任务名称" />
                <button id="new-workspace" type="button" className="button compact">创建并选用</button></div>
            </div>
          </div>
          <div className="field">
            <span id="engine-label"><span className="required">*必填</span> 引擎</span>
            <div role="radiogroup" aria-labelledby="engine-label" id="agent-engine">
              {Object.entries(engineNames).map(([id, label]) => <div className="engine-row" key={id}>
                <label><input type="radio" name="engine" value={id} defaultChecked={id === "codex"} /> {label}</label>
                <button type="button" className="text-button" data-install={id} aria-label={(installGuides[id] ? "安装指南 " : "一键安装 ") + label} hidden>{installGuides[id] ? "安装指南" : "一键安装"}</button>
              </div>)}
            </div>
          </div>
          <div className="field-auto-grid">
            <label className="field" id="released-field" hidden><span>用旧会话创建 Agent</span>
              <select id="released-window"><option value="">选择已释放的会话</option></select>
            </label>
            <div className="field"><label htmlFor="session-source"><span className="required">*必填</span> 会话</label>
              <div className="field-actions">
                <select id="session-source" disabled><option value="" disabled>请选择会话</option><option value="new">新建</option><option value="latest" hidden disabled>恢复最近会话</option><option value="history">选择原生历史会话</option></select>
                <button className="button compact" type="button" id="open-engine-login" hidden>打开登录终端</button>
              </div>
            </div>
          </div>
          <p id="trae-create-notice" className="field-hint" hidden>{traeAccountNotice}</p>
          <div className="field-auto-grid">
            <label className="field" id="history-field" hidden><span><span className="required">*必填</span> 历史会话</span><select id="history-session" required disabled></select></label>
            <fieldset id="history-action" hidden><legend>打开方式</legend>
              <label><input type="radio" name="historyAction" value="resume" defaultChecked /> 使用原会话</label>
              <label><input type="radio" name="historyAction" value="fork" /> 创建分支</label>
            </fieldset>
          </div>
          <div className="field-auto-grid">
            <label className="field">终端类型<select id="agent-terminal-mode"/></label>
            <label className="field"><span>初始模型</span><select id="agent-model"></select></label>
            <label className="field"><span>推理档位</span><select id="agent-effort"></select></label>
            <label className="field"><span id="mode-label">初始模式</span><select id="agent-mode"></select><small className="field-hint" id="agent-approval-hint" hidden>禁止弹窗仅供无人值守窗口使用。{cardHint}</small></label>
            <label className="field" id="copilot-approval-field" hidden><span>审批权限</span><select id="copilot-approval"><option value="">跟随引擎默认</option><option value="ask">需要审批</option><option value="auto">自动审批</option></select></label>
          </div>
          <div className="quota-row"><div className="quota-info" id="engine-quota" role="status"></div><button className="text-button" id="refresh-quota" type="button">刷新额度</button></div>
          <div className="model-feedback">
            <span id="catalog-status" role="status"></span>
            <button id="quick-install-engine" className="button compact primary" type="button" hidden>一键安装</button>
            <button id="install-guide-fallback" className="text-button" type="button" hidden>官方指南 ↗</button>
            <button id="reload-catalog" className="text-button" type="button" hidden>重新读取</button>
          </div>
          <p id="create-error" className="form-error" role="alert" hidden></p>
        </div>
        <footer className="dialog-footer"><button className="button" type="button" data-close="">取消</button><button className="button primary" type="submit" id="create-agent">打开终端</button></footer>
      </form>
      {external&&<form onSubmit={event=>void apply(event)}>
        <div className="dialog-body">
          <label className="field">外部 Agent 分享链接<input name="link" required maxLength={1500} autoComplete="off" placeholder="粘贴对方发给你的分享链接（ffcp://…）"/></label>
          <p className="field-hint">粘贴后将进入「接入外部 Agent」确认申请，默认单向使用，不会反向开放你的 Agent。</p>
          {feedback&&<p className="form-error" role="alert">{feedback}</p>}
        </div>
        <footer className="dialog-footer"><button className="button" data-dialog-cancel type="button" onClick={()=>dialog.current?.close()}>取消</button>
          <button className="button primary" type="submit" disabled={sending}>下一步：接入外部 Agent</button></footer>
      </form>}
    </dialog>
    <dialog id="engine-login-dialog" aria-labelledby="engine-login-title">
      <header className="dialog-header"><h2 id="engine-login-title">引擎登录</h2><button type="button" className="icon-button" data-close="" aria-label="关闭">×</button></header>
      <div id="zcode-login-providers" className="dialog-body" hidden><button type="button" className="button" value="bigmodel">智谱 BigModel 登录</button> <button type="button" className="button" value="zai">Z.AI 登录</button></div>
      <p id="trae-login-notice" className="field-hint" hidden>{traeAccountNotice}</p>
      <div id="engine-login-terminal" />
      <footer className="dialog-footer"><button className="button" data-close="" type="button">取消</button><span id="engine-login-status" role="status"></span><button type="button" className="button primary" id="verify-engine-login">检查登录状态</button></footer>
    </dialog>
    <dialog id="dsh-credentials-dialog" aria-labelledby="dsh-credentials-title">
      <form id="dsh-credentials-form" method="dialog">
        <header className="dialog-header"><h2 id="dsh-credentials-title">配置 DeepSeek API Key</h2><button type="button" className="icon-button" data-close="" aria-label="关闭">×</button></header>
        <div className="dialog-body">
          <p id="dsh-credentials-intro" className="field-hint">DeepSeek Harness（dsh）需要有效的 DEEPSEEK_API_KEY 才能调用模型。密钥将仅保存在本机 <code>~/.dsh/.credentials.yaml</code>，保存后自动热加载生效。</p>
          <p id="dsh-credentials-current" className="field-hint" role="status"></p>
          <label className="field">
            <span>DEEPSEEK_API_KEY</span>
            <div style={{display:"flex", gap:"6px", alignItems:"center"}}>
              <input id="dsh-api-key-input" type="password" required autoComplete="off" spellCheck={false} placeholder="sk-..." style={{flex:1}}/>
              <button id="dsh-toggle-key-visibility" className="button compact" type="button">显示</button>
            </div>
          </label>
          <p id="dsh-credentials-error" className="form-error" role="alert" hidden></p>
        </div>
        <footer className="dialog-footer">
          <button className="button" data-close="" type="button">稍后配置</button>
          <button className="button primary" type="submit" id="dsh-credentials-save">保存密钥</button>
        </footer>
      </form>
    </dialog>
    <dialog id="approval-dialog" aria-labelledby="approval-title">
      <form method="dialog">
        <header className="dialog-header"><h2 id="approval-title">切换审批</h2><button className="icon-button" value="cancel" aria-label="关闭">×</button></header>
        <div className="dialog-body">
          <label className="field"><span>审批权限</span><select id="approval-choice"><option value="ask">需要审批</option><option value="auto">自动审批</option><option value="skip-permissions" hidden>完全放行（原生终端）</option></select></label>
          <p className="field-hint" id="approval-detail"></p>
          <p className="field-hint" id="approval-restart-note"></p>
          <p id="approval-save-error" className="form-error" role="alert" hidden/>
        </div>
        <footer className="dialog-footer"><button className="button" value="cancel">取消</button><button className="button" value="native" id="native-approval" hidden>当前终端规则</button><button className="button save-progress" value="save" id="save-approval" hidden>仅保存启动设置</button><button className="button primary save-progress" value="apply" id="apply-approval">重启并应用</button></footer>
      </form>
    </dialog></>
  );
}
