export function PanelLoading({label="正在加载…",error,retry}:{label?:string;error?:string;retry?:()=>void}) {
  if(error) return <div className="panel-loading" role="alert">
    {error}{retry && <button type="button" className="ui-button" onClick={retry}>重试</button>}
  </div>;
  return <div className="panel-loading" role="status">
    <span className="chat-sync-spinner" aria-hidden="true"/>{label}
  </div>;
}
