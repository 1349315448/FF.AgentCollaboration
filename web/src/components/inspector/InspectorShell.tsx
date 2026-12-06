import { lazy, Suspense, useEffect, useLayoutEffect, useRef, useState } from "react";
import { WorkspaceIcon } from "../layout/WorkspaceIcon";
import "../../styles/inspector.css";
import "../../styles/git.css";
import { useWorkbench } from "../../store/workbenchStore";
import { knowledgeModeFor, knowledgeUiLocal } from "../../services/knowledge";
import { navigation } from "../../services/navigation";
import { useGitWorkspace } from "./gitWorkspace";
import type { ChatFileSelection } from "./ChatFilePreview";

const ChatFilePreview=lazy(()=>import("./ChatFilePreview"));
const CodeViewer=lazy(()=>import("./CodeViewer"));
const CollaborationDocuments=lazy(()=>import("./CollaborationDocuments"));
const KnowledgeBrowser=lazy(()=>import("./KnowledgeBrowser"));
const GitPanel=lazy(()=>import("./GitPanel"));

const sections=[["files","文件","files"],["changes","变更","changes"],["docs","文档","docs"],["knowledge","知识库","knowledge"]] as const;
type SectionId=(typeof sections)[number][0];
type TabId=SectionId|"attachments";

export function InspectorShell() {
  const [current,select]=useState<TabId>("files");
  const [visited,setVisited]=useState<SectionId[]>(["files"]);
  const [location,locate]=useState<{project:string;path:string;line?:number;sequence:number}>();
  const [attachments,setAttachments]=useState<ChatFileSelection>();
  const [documentLink,setDocumentLink]=useState({topic:"",id:"",sequence:0});
  const {snapshot,topic,inspectorOpen,inspectorWide}=useWorkbench();
  const {taskPath,taskWorkspaces,selectTask}=useGitWorkspace();
  const project=topic?.project??snapshot?.project;
  const fileProject=taskPath??project;
  const previousFocus=useRef<HTMLElement>(null);
  const tabRefs=useRef(new Map<TabId,HTMLButtonElement>());

  function show(id:TabId) {
    if (id==="knowledge"&&!knowledgeUiLocal) return;
    select(id);
    if (id!=="attachments") setVisited(items=>items.includes(id)?items:[...items,id]);
  }

  function closeAttachments() {
    setAttachments(undefined);
    select(prev=>prev==="attachments"?"files":prev);
    window.requestAnimationFrame(()=>previousFocus.current?.focus({preventScroll:true}));
  }
  useLayoutEffect(()=>{
    if (!inspectorOpen) {
      setAttachments(undefined);
      select(prev=>prev==="attachments"?"files":prev);
    }
  },[inspectorOpen]);

  useEffect(()=>{
    locate(undefined);
    setAttachments(undefined);
    select(prev=>prev==="attachments"?"files":prev);
    const reveal=(event:Event)=>{
      const file=(event as CustomEvent<{project:string;path:string;line?:number}>).detail;
      navigation.openInspector();show("files");
      locate(previous=>({...file,sequence:(previous?.sequence??0)+1}));
    };
    const openAttachments=(event:Event)=>{
      const detail=(event as CustomEvent<ChatFileSelection>).detail;
      const picked=detail.files.find(f=>f.key===detail.selected);
      if (picked?.project && picked?.path) {
        navigation.openInspector();show("files");
        locate(previous=>({project:picked.project!,path:picked.path!,sequence:(previous?.sequence??0)+1}));
        return;
      }
      previousFocus.current=document.activeElement as HTMLElement|null;
      navigation.openInspector();
      setAttachments(detail);
      show("attachments");
    };
    const openDocument=(event:Event)=>{
      const {topic:owner,id}=(event as CustomEvent<{topic:string;id:string}>).detail;
      if (owner!==topic?.id) return;
      navigation.openInspector();show("docs");
      setDocumentLink(v=>({topic:owner,id,sequence:v.sequence+1}));
    };
    const openSection=(event:Event)=>{
      navigation.openInspector();
      show((event as CustomEvent<SectionId>).detail);
    };
    window.addEventListener("ff:open-chat-files",openAttachments);
    window.addEventListener("ff:locate-file",reveal);
    window.addEventListener("ff:open-document",openDocument);
    window.addEventListener("ff:inspector-section",openSection);
    return ()=>{
      window.removeEventListener("ff:open-chat-files",openAttachments);
      window.removeEventListener("ff:locate-file",reveal);
      window.removeEventListener("ff:open-document",openDocument);
      window.removeEventListener("ff:inspector-section",openSection);
    };
  },[topic?.id]);
  useEffect(()=>{locate(undefined);setAttachments(undefined);select(prev=>prev==="attachments"?"files":prev);},[taskPath]);

  function handleKeyDown(id:TabId,event:React.KeyboardEvent) {
    const options:TabId[]=sections.filter(([section])=>section!=="knowledge"||knowledgeUiLocal).map(([section])=>section);
    if (attachments) options.push("attachments");
    const index=options.indexOf(id);
    const next={ArrowLeft:(index+options.length-1)%options.length,ArrowRight:(index+1)%options.length,Home:0,End:options.length-1}[event.key];
    if (next===undefined) return;
    event.preventDefault();
    const target=options[next];
    show(target);
    tabRefs.current.get(target)?.focus();
  }

  return <aside id="inspector-shell" aria-label="预览与文件" hidden onKeyDown={event=>{
    if (current==="attachments"&&attachments&&event.key==="Escape") {event.stopPropagation();closeAttachments();}
  }}>
    <div id="inspector-toolbar-host" className="inspector-header">
      <div role="tablist" aria-label="右侧视图">{sections.map(([id,label,icon])=>
        <button key={id} id={"inspector-tab-"+id} type="button" role="tab" aria-controls={"inspector-panel-"+id}
          className="ui-button ui-button--ghost ui-button--compact" aria-selected={current===id} tabIndex={current===id?0:-1}
          ref={element=>{if (element) tabRefs.current.set(id,element);else tabRefs.current.delete(id);}}
          disabled={id==="knowledge"&&!knowledgeUiLocal} aria-label={label} title={label}
          onClick={()=>show(id)} onKeyDown={event=>handleKeyDown(id,event)}><WorkspaceIcon name={icon}/><span>{label}</span></button>)}
        {attachments&&<span className="inspector-tab-attachments" data-active={current==="attachments"}>
          <button id="inspector-tab-attachments" type="button" role="tab" aria-controls="inspector-panel-attachments"
            className="ui-button ui-button--ghost ui-button--compact" aria-selected={current==="attachments"} tabIndex={current==="attachments"?0:-1}
            ref={element=>{if (element) tabRefs.current.set("attachments",element);else tabRefs.current.delete("attachments");}}
            aria-label="附件预览" title="附件预览"
            onClick={()=>show("attachments")} onKeyDown={event=>handleKeyDown("attachments",event)}><WorkspaceIcon name="docs"/><span>附件</span></button>
          <button type="button" className="ui-button ui-button--ghost ui-button--compact inspector-tab-close"
            aria-label="关闭附件预览" title="关闭附件预览（Esc）" onClick={closeAttachments}><WorkspaceIcon name="close"/></button>
        </span>}
      </div>
      {!!taskWorkspaces?.length && ["files","changes"].includes(current)&&
        <select aria-label="代码工作区" value={taskPath??""} onChange={event=>selectTask?.(event.target.value)}>
          <option value="">项目目录</option>
          {taskWorkspaces.map(task=><option key={task.path} value={task.path} title={task.branch}>{task.name}</option>)}
        </select>}
      <button type="button" className="ui-button ui-button--ghost ui-button--compact" aria-pressed={inspectorWide}
        aria-label={inspectorWide?"标准宽度":"宽屏展开"} title={inspectorWide?"标准宽度":"宽屏展开"}
        onClick={()=>navigation.setInspectorWide(!inspectorWide)}><WorkspaceIcon name="wide"/><span>{inspectorWide?"标准":"宽屏"}</span></button>
      <button type="button" className="ui-button ui-button--ghost ui-button--compact"
        aria-label="关闭右侧抽屉" title="关闭右侧抽屉（Ctrl+Alt+B）"
        onClick={()=>navigation.toggleInspector()}><WorkspaceIcon name="close"/></button>
    </div>
    <div id="inspector-content" data-section={current==="attachments"?"preview":current}>
      {!project?<p className="inspector-empty">请先选择项目</p>:
        <Suspense fallback={<p className="inspector-empty">正在打开…</p>}>
          {sections.filter(([id])=>visited.includes(id)).map(([id])=>
            <section key={id} id={"inspector-panel-"+id} className="inspector-view" hidden={id!==current}
              role="tabpanel" aria-labelledby={"inspector-tab-"+id}>
              {id==="files"?<CodeViewer key={location?.project??fileProject} project={location?.project??fileProject!} reveal={location}/>:
               id==="changes"?<GitPanel key={fileProject}/>:
               id==="docs"?<CollaborationDocuments key={(topic?.id??project)+documentLink.sequence} project={project} topic={topic?.id}
                 revision={snapshot?.timelineTopic===topic?.id?snapshot?.timeline?.[0]?.id:undefined}
                 initial={documentLink.topic===topic?.id?documentLink.id:""}/>:
               <KnowledgeBrowser project={project} topic={topic?.id} mode={knowledgeModeFor(snapshot?.knowledgeModes,project)}/>}
            </section>)}
          {attachments&&<section id="inspector-panel-attachments" className="inspector-view" hidden={current!=="attachments"}
            role="tabpanel" aria-labelledby="inspector-tab-attachments">
            <ChatFilePreview key={attachments.selected} selection={attachments}/>
          </section>}
        </Suspense>}
    </div>
  </aside>;
}
