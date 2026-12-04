import { navigation } from "../../services/navigation";
import { useWorkbench } from "../../store/workbenchStore";

export type MobileSurface = "chat"|"terminal"|"topics";

export function MobileNavigation({surface,select}:{surface:MobileSurface;select:(value:MobileSurface)=>void}) {
  return <nav className="mobile-navigation" aria-label="手机工作区">
    {([["chat","群聊"],["terminal","成员与终端"],["topics","小组"]] as const).map(([value,label])=>
      <button key={value} type="button" className="ui-button ui-button--ghost"
        aria-pressed={surface===value} onClick={()=>{if(value!=="topics")navigation.showWorkspaceSurface(value);select(value);}}>{label}</button>
    )}
    <button type="button" className="ui-button ui-button--ghost"
      onClick={()=>window.dispatchEvent(new Event("ff:open-settings"))}>设置</button>
  </nav>;
}

export function MobileTopics({onSelect}:{onSelect:()=>void}) {
  const {snapshot,selectedTopicId}=useWorkbench();
  return <nav className="mobile-topics" aria-label="切换小组">
    {(snapshot?.topics??[]).map(topic=><button type="button" key={topic.id} className="ui-button ui-button--ghost"
      aria-current={topic.id===selectedTopicId?"page":undefined} onClick={()=>{void navigation.switchTopic(topic.id);onSelect();}}>
      <strong>{topic.name}</strong><small>{topic.project}{topic.status==="finished"?" · 已归档":""}</small>
    </button>)}
  </nav>;
}
