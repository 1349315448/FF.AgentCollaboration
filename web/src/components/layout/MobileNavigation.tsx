import { navigation } from "../../services/navigation";
import { useWorkbench } from "../../store/workbenchStore";
import { TeamProposalControl } from "../dialogs/TeamProposalDialog";
import { topicCounts } from "./topicCounts";

export type MobileSurface = "chat"|"terminal"|"topics"|"settings";

export function MobileNavigation({surface,select}:{surface:MobileSurface;select:(value:MobileSurface)=>void}) {
  return <nav className="mobile-navigation" aria-label="手机工作区">
    {([["chat","群聊"],["terminal","成员与终端"],["topics","小组"],["settings","设置"]] as const).map(([value,label])=>
      <button key={value} type="button" className="ui-button ui-button--ghost"
        aria-pressed={surface===value} onClick={()=>{if(value==="chat" || value==="terminal")navigation.showWorkspaceSurface(value);select(value);}}>{label}</button>
    )}
  </nav>;
}

export function MobileTopics({onSelect}:{onSelect:()=>void}) {
  const {snapshot,selectedTopicId,rosters}=useWorkbench();
  const project = snapshot?.project;
  const topics = snapshot?.topics ?? [];
  return <section className="mobile-topics" aria-labelledby="mobile-topics-title">
    <header className="mobile-topics-header">
      <h1 id="mobile-topics-title">小组</h1>
      <TeamProposalControl/>
      <button type="button" className="ui-button ui-button--primary" disabled={!project}
        onClick={()=>project && navigation.addTopic(project)}>＋ 新建</button>
    </header>
    <ul className="mobile-topic-list">
      {topics.map(topic=>{
        const {online,total,unread} = topicCounts(topic.id,rosters,snapshot);
        return <li key={topic.id}><button type="button" className="mobile-topic-card"
          aria-current={topic.id===selectedTopicId?"page":undefined} onClick={()=>{
            void navigation.switchTopic(topic.id);onSelect();
          }}>
          <span className="mobile-topic-title">
            <span className="nav-dot" data-activity={topic.activity} aria-hidden="true"/>
            <strong>{topic.name}</strong>
            <small title="在线 / 总数">{online}/{total}</small>
            {unread>0 && <span className="tag-inbox" title={unread+" 条待处理"}>{unread}</span>}
          </span>
          <span className="mobile-topic-meta">
            <small title={topic.project}>{topic.project}</small>
            {topic.status==="finished" && <span className="topic-tab-archived">已归档</span>}
          </span>
        </button></li>;
      })}
    </ul>
    {!topics.length && <p className="mobile-topics-empty">{project?"当前还没有小组。":"选择项目后可创建小组。"}</p>}
  </section>;
}
