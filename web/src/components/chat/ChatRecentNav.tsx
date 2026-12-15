import { useMemo } from "react";
import { formatFullDateTime, groupRecentConversations, type ChatPost } from "./chatModel";

export function ChatRecentNav({posts, collapsed, drawer, close, onSelect}:{
  posts:ChatPost[]; collapsed:boolean; drawer:boolean; close:()=>void; onSelect:(postId:string)=>void;
}) {
  const items=useMemo(()=>groupRecentConversations(posts),[posts]);
  return <>
    {drawer && <button type="button" className="recent-shade" aria-label="关闭最近对话" onClick={close}/>}
    <aside className="chat-recent" aria-label="最近对话" data-collapsed={collapsed} data-drawer={drawer}>
      <header>
        <span>最近对话</span>
        <div className="chat-recent-head-actions">
          <small>{items.length}</small>
          <button type="button" className="text-button recent-small" aria-label="收起最近对话" onClick={close}>×</button>
        </div>
      </header>
      <div className="chat-recent-list">
        {items.map(item=><button key={item.rootId} type="button" className="chat-recent-item" title={item.title}
          onClick={()=>{onSelect(item.focusId);if(drawer)close();}}>
          <div className="chat-recent-title">
            <span>{item.title}</span>
            {item.count>1 && <small className="chat-recent-count">{item.count} 条</small>}
          </div>
          <time className="chat-recent-time" dateTime={item.lastAt}>{formatFullDateTime(item.lastAt)}</time>
        </button>)}
        {!items.length && <p className="chat-recent-empty">暂无对话记录</p>}
      </div>
    </aside>
  </>;
}
