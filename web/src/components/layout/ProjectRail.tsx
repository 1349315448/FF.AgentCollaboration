import { useEffect, useLayoutEffect, useRef, useState } from "react";
import { useWorkbench, type Topic, type ProjectTotals } from "../../store/workbenchStore";
import { navigation, projectKey, remoteOnline } from "../../services/navigation";
import { fitProjectPath } from "../../services/projectPath";
import {CooperationTree} from "./CooperationTree";
import {PlatformUpdates} from "./PlatformUpdates";
import { RowActions } from "./RowActions";
import { TopicActions } from "./TopicActions";
import { WorkspaceIcon } from "./WorkspaceIcon";
import { ProjectKnowledgeDialog } from "../dialogs/ProjectKnowledgeDialog";
import { knowledgeUiLocal } from "../../services/knowledge";

// A selected path opens on page load. Remounting its parent preserves later user choices.
const touchedBranches = new Set<string>();

function useBranch(key:string, selected:boolean) {
  const storageKey = "lx.agent.workbench.tree."+key;
  const [expanded, set] = useState(()=>{
    if (selected && !touchedBranches.has(key)) return true;
    try { return localStorage.getItem(storageKey)==="true"; }
    catch { return selected; }
  });
  const wasSelected=useRef(selected);
  function change(value:boolean) {
    touchedBranches.add(key);
    set(value);
    try { localStorage.setItem(storageKey,String(value)); } catch { /* 当前页面仍可正常展开。 */ }
  }
  useEffect(()=>{
    if (selected && !wasSelected.current) change(true);
    wasSelected.current=selected;
  },[selected]);
  return {expanded, toggle:()=>change(!expanded)};
}

function TopicBranch({topic}:{topic:Topic}) {
  const {snapshot,rosters,selectedTopicId,selectedAgentId}=useWorkbench();
  const selected=topic.id===selectedTopicId;
  const primary=selected && !selectedAgentId;
  const {expanded,toggle}=useBranch("topic."+topic.id,selected);
  const {members, unread}=rosters.get(topic.id)!;
  const remotes=snapshot?.federation?.remotes.filter(r=>r.topicId===topic.id) ?? [];
  const online=members.filter(m=>m.agent.online).length + remotes.filter(remoteOnline).length;
  const row=useRef<HTMLDivElement>(null);
  useEffect(()=>{if (selected) row.current?.scrollIntoView({block:"nearest",inline:"nearest"});},[selected]);
  return <li data-nav-topic={topic.id}>
    <div ref={row} className="tree-row topic-choice" data-topic={topic.id} data-selected={selected}
      data-selection={selected ? primary ? "current" : "context" : undefined} data-activity={topic.activity}
      onClick={event=>{if (!(event.target as Element).closest("button")) void navigation.switchTopic(topic.id);}}>
      <button type="button" className="tree-arrow" aria-label={(expanded?"收起":"展开")+topic.name+"的 Agent"} aria-expanded={expanded} onClick={toggle}>
        <WorkspaceIcon name={expanded?"down":"right"}/></button>
      <button type="button" className="topic-label" aria-current={primary?"page":undefined} title={topic.name}
        onClick={()=>void navigation.switchTopic(topic.id)}><span className="nav-dot"/>{topic.name}</button>
      {unread>0 && <span className="tag-inbox" title={unread+" 条待处理"}>{unread}</span>}
      <small className="tree-total">{topic.status==="finished" && members.length===0 ? "Agent 已释放" : online+"/"+(members.length+remotes.length)}</small>
      <TopicActions topic={topic}/>
    </div>
    {expanded && <CooperationTree topic={topic} members={members}/>}
  </li>;
}

function ProjectBranch({path,total,topics,onSettings}:{path:string;total:ProjectTotals;topics:Topic[];onSettings:()=>void}) {
  const {snapshot,topic}=useWorkbench();
  const key=projectKey(path), current=!!snapshot?.project && projectKey(snapshot.project)===key;
  const project=useBranch("project."+key,current);
  const archived=topics.filter(t=>t.status==="finished");
  const archive=useBranch("archive."+key,current && topic?.status==="finished");
  const name=useRef<HTMLElement>(null);
  useLayoutEffect(()=>{
    const el=name.current!;
    const fit=()=>fitProjectPath(el);
    fit();const observer=new ResizeObserver(fit);observer.observe(el);
    return ()=>observer.disconnect();
  },[path]);
  const topicIds=new Set(topics.map(t=>t.id));
  const remotes=new Map(snapshot?.federation?.remotes.filter(r=>topicIds.has(r.topicId)).map(r=>[r.id,r]));
  const active=total.agents-total.offline + [...remotes.values()].filter(remoteOnline).length;
  const description=path+" · "+total.topics+" 小组 · 工作 "+total.working+" · 空闲 "+total.idle+" · 离线 "+total.offline;
  return <li data-project={path}>
    <div className="tree-row project-button" data-key={key} id={current?"current-project":undefined}
      data-selected={current} data-activity={(total.agents || remotes.size) && !active ? "offline" : total.activity} title={description}
      onClick={event=>{if (!(event.target as Element).closest("button")) project.toggle();}}>
      <button type="button" className="project-select" aria-expanded={project.expanded} aria-label={description} onClick={project.toggle}
        onKeyDown={event=>{if (knowledgeUiLocal && event.key==="F2") {event.preventDefault(); onSettings();}}}>
        <WorkspaceIcon name={project.expanded?"down":"right"}/><span className="nav-dot"/>
        <strong ref={name} id={current?"project-name":undefined} data-path={path} title={path}/>
      </button>
      <small className="tree-total">{active}/{total.agents+remotes.size}</small>
      <RowActions label={path+"的项目操作"}>
        {knowledgeUiLocal&&<button type="button" onClick={onSettings}>项目设置</button>}
        <button type="button" onClick={()=>navigation.addTopic(path)}>创建小组</button>
        <button type="button" className="danger" onClick={()=>navigation.removeProject(path)}>移除项目</button>
      </RowActions>
    </div>
    {project.expanded && <ul>{topics.filter(t=>t.status!=="finished").map(t=><TopicBranch key={t.id} topic={t}/>)}
      {archived.length>0 && <li><button type="button" className="tree-archive" aria-expanded={archive.expanded} onClick={archive.toggle}>
        <WorkspaceIcon name={archive.expanded?"down":"right"}/>已归档 ({archived.length})</button>
        {archive.expanded && <ul>{archived.map(t=><TopicBranch key={t.id} topic={t}/>)}</ul>}</li>}
    </ul>}
  </li>;
}

export function ProjectRail() {
  const {snapshot,totals}=useWorkbench();
  const version=snapshot?.version?"Base v"+snapshot.version:"Base";
  const [settingsPath,setSettingsPath]=useState<string>();
  return <aside className="project-sidebar" aria-label="项目">
    <div id="project-rail">
      <div className="project-tools">
        <div className="project-tools-left">
          <div className="platform-mark">
            <button id="project-collapse" type="button" className="ui-button ui-button--ghost ui-button--compact"
              aria-controls="project-rail" aria-expanded="true" aria-label="收起项目栏" onClick={()=>navigation.toggleRail()}>
              <img src="/platform-mark.svg" width="20" height="20" alt=""/>
            </button>
            <span className="connection" id="connection" role="status" title="连接中" aria-label="连接中">连接中</span>
          </div>
          <strong>项目</strong>
        </div>
        <button type="button" className="text-button" id="add-project" aria-label="打开项目文件夹" disabled={!snapshot}>＋ 项目</button>
      </div>
      <nav id="project-tabs" aria-label="项目、小组与 Agent"><ul>{snapshot?.projects.map(path=><ProjectBranch key={projectKey(path)} path={path} total={totals.get(projectKey(path))!} onSettings={()=>setSettingsPath(path)}
        topics={snapshot.topics.filter(t=>projectKey(t.project)===projectKey(path))}/>)}</ul></nav>
      <footer className="brand">
        <PlatformUpdates version={version}/>
      </footer>
    </div>
    {settingsPath && <ProjectKnowledgeDialog key={settingsPath} project={settingsPath} onClose={()=>setSettingsPath(undefined)}/>}
  </aside>;
}
