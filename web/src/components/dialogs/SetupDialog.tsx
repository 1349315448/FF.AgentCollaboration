export function SetupDialog() {
  return (
    <dialog id="setup-dialog" closedby="none" aria-labelledby="setup-title">
      <form id="setup-form">
        <header className="dialog-header"><h2 id="setup-title">初始化 FF.Agent 工作台</h2></header>
        <div className="dialog-body">
          <p className="setup-intro">选择缓存位置。数据库保存在所选目录下，长消息交接放在 handoffs/。话题归档由项目知识库管理。</p>
          <label>本端节点名称<input id="setup-node-name" maxLength={60} required autoComplete="off"/></label>
          <div id="setup-paths"></div>
          <p className="form-error" id="setup-error" role="alert" hidden></p>
        </div>
        <footer className="dialog-footer">
          <button type="button" className="button" id="setup-retry" hidden>重试</button>
          <button type="submit" className="button primary" id="setup-submit">初始化</button>
        </footer>
      </form>
    </dialog>
  );
}
