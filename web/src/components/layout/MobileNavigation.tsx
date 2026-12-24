import { useEffect, useState } from "react";
import { useMobileViewport } from "../../services/mobileViewport";
import { navigation } from "../../services/navigation";
import { remoteWorkbench } from "../../services/workbenchPage";
import { useWorkbench } from "../../store/workbenchStore";
import { TeamProposalControl } from "../dialogs/TeamProposalDialog";
import {WorkspaceIcon} from "./WorkspaceIcon";
import { topicCounts } from "./topicCounts";

export type MobileSurface = "chat"|"terminal"|"topics"|"settings";

const keyboardInputs = 'textarea:not([readonly]), input:is(:not([type]), [type=text], [type=search], [type=email], [type=password], [type=tel], [type=url], [type=number]):not([readonly]), [contenteditable=true]';

export function MobileNavigation({surface,select}:{surface:MobileSurface;select:(value:MobileSurface)=>void}) {
  const mobile=useMobileViewport();
  const [keyboardOpen,setKeyboardOpen]=useState(false);
  useEffect(()=>{
    if (!mobile) return;
    // Portal 的同源外层窗口才有软键盘引起的可见视口变化。
    const host=remoteWorkbench && window.frameElement ? window.parent : window;
    const visual=host.visualViewport;
    let width=0, restingHeight=0, frame=0;
    function measure() {
      const height=visual ? visual.height*visual.scale : host.innerHeight;
      if (width!==host.innerWidth) {
        width=host.innerWidth;
        restingHeight=0;
      }
      // resizes-content 同时缩放布局和可见视口，需要保留同宽时键盘收起的高度。
      restingHeight=Math.max(restingHeight,host.innerHeight,height);
      setKeyboardOpen(document.activeElement?.matches(keyboardInputs)===true
        && restingHeight-height>=100);
    }
    function afterFocusChange() {
      cancelAnimationFrame(frame);
      frame=requestAnimationFrame(measure);
    }
    measure();
    visual?.addEventListener("resize",measure);
    host.addEventListener("resize",measure);
    document.addEventListener("focusin",measure);
    document.addEventListener("focusout",afterFocusChange);
    return ()=>{
      visual?.removeEventListener("resize",measure);
      host.removeEventListener("resize",measure);
      document.removeEventListener("focusin",measure);
      document.removeEventListener("focusout",afterFocusChange);
      cancelAnimationFrame(frame);
    };
  },[mobile]);
  return <nav className="mobile-navigation" aria-label="手机工作区" hidden={keyboardOpen}>
    {([["chat","群聊","bubbles"],["terminal","成员与终端","monitor"],["topics","小组","members"],["settings","设置","settings"]] as const).map(([value,label,icon])=>
      <button key={value} type="button" className="ui-button ui-button--ghost"
        aria-pressed={surface===value} onClick={()=>{if(value==="chat" || value==="terminal")navigation.showWorkspaceSurface(value);select(value);}}><WorkspaceIcon name={icon}/>{label}</button>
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
