import { useEffect, useState } from "react";
import { request } from "../../services/api";
import { confirmAction } from "../../services/feedback";
import { useWorkbench } from "../../store/workbenchStore";
import { WorkspaceIcon } from "../layout/WorkspaceIcon";
import { MarkdownBody } from "./MarkdownBody";
import { PreviewTitleBar } from "./PreviewTitleBar";
import type { KnowledgeMode } from "../../services/knowledge";
import { buildKnowledgeTree, defaultFolderOpen, mergeKnowledgeScopes, type KnowledgeEntry, type KnowledgeFolderNode } from "./knowledgeTree";

interface KnowledgeDocument { path:string; fullPath?:string; content:string; body?:string; version?:string; frontmatter?:{topicId?:string} }
const recordsPageSize=40;

function knowledgeUrl(route:string, project:string, topicId?:string, params:Record<string,string> = {}) {
  return "/knowledge/"+route+"?"+new URLSearchParams({project, ...(topicId?{topicId}:{}), ...params});
}

function markdown(document:KnowledgeDocument) {
  return document.body ?? document.content.replace(/^\uFEFF?---[ \t]*\r?\n(?:.*\r?\n)*?(?:---|\.\.\.)[ \t]*(?:\r?\n|$)/, "");
}

export default function KnowledgeBrowser({project,topic,mode}:{project:string;topic?:string;mode:KnowledgeMode}) {
  const {snapshot}=useWorkbench();
  const [query,setQuery]=useState("");
  const [history,setHistory]=useState<{project:string;topic?:string}>();
  const includeArchived=history?.project===project && history.topic===topic;
  const [recordTopic,setRecordTopic]=useState<string>();
  const [offset,setOffset]=useState(0);
  const [more,setMore]=useState(false);
  const recordsOnly=!!topic && recordTopic===topic;
  const [entries,setEntries]=useState<KnowledgeEntry[]>([]);
  const [preview,setPreview]=useState(false);
  const [selection,select]=useState("");
  const [document,setDocument]=useState<KnowledgeDocument>();
  const [draft,setDraft]=useState<string>();
  const [searching,setSearching]=useState(false);
  const [saving,setSaving]=useState(false);
  const [listError,setListError]=useState("");
  const [documentError,setDocumentError]=useState("");
  const [revision,setRevision]=useState(0);
  const [documentRevision,reloadDocument]=useState(0);
  const [folderOverrides,setFolderOverrides]=useState<Record<string,boolean>>({});
  useEffect(()=>{setFolderOverrides({});},[project,topic,recordsOnly]);
  function folderOpen(key:string,fallback:boolean) {
    return key in folderOverrides ? folderOverrides[key] : fallback;
  }
  function toggleFolder(key:string,open:boolean) {
    setFolderOverrides(prev=>prev[key]===open?prev:{...prev,[key]:open});
  }

  useEffect(()=>{
    if (mode==="disabled") return;
    const control=new AbortController();
    setSearching(true);
    setListError("");
    const trimmed=query.trim();
    const timer=setTimeout(()=>{
      const baseParams:Record<string,string>=includeArchived ? {includeArchived:"true"} : {};
      const load = recordsOnly
        ? request<KnowledgeEntry[]>(knowledgeUrl("search",project,topic,{...baseParams,query:trimmed,limit:String(recordsPageSize+1),recordsOnly:"true",offset:String(offset)}),{signal:control.signal})
            .then(rows=>({rows:rows.slice(0,recordsPageSize),hasMore:rows.length>recordsPageSize}))
        : trimmed
        ? request<KnowledgeEntry[]>(knowledgeUrl("search",project,topic,{...baseParams,query:trimmed,limit:"100"}),{signal:control.signal})
            .then(rows=>({rows,hasMore:false}))
        : Promise.all([
            request<KnowledgeEntry[]>(knowledgeUrl("search",project,topic,{...baseParams,scope:"project",limit:"100"}),{signal:control.signal}),
            ...(topic ? [request<KnowledgeEntry[]>(knowledgeUrl("search",project,topic,{...baseParams,scope:"topic",limit:"100"}),{signal:control.signal})] : []),
            request<KnowledgeEntry[]>(knowledgeUrl("search",project,topic,{...baseParams,scope:"agent",limit:"100"}),{signal:control.signal}),
          ]).then(groups=>({rows:mergeKnowledgeScopes(groups),hasMore:false}));
      load.then(({rows,hasMore})=>{
        if (!control.signal.aborted) {
          setMore(hasMore);
          setEntries(rows);
        }
      }).catch(error=>{
        if (!control.signal.aborted) {setEntries([]);setListError(error.message);}
      }).finally(()=>{if (!control.signal.aborted) setSearching(false);});
    },trimmed?180:0);
    return ()=>{clearTimeout(timer);control.abort();};
  },[project,topic,mode,query,revision,recordsOnly,offset,includeArchived]);
  useEffect(()=>{
    setDocument(undefined);
    setDocumentError("");
    if (!selection || mode==="disabled") return;
    const control=new AbortController();
    request<KnowledgeDocument>(knowledgeUrl("document",project,topic,{path:selection}),{signal:control.signal})
      .then(value=>{if (!control.signal.aborted) setDocument(value);})
      .catch(error=>{if (!control.signal.aborted) setDocumentError(error.message);});
    return ()=>control.abort();
  },[project,topic,mode,selection,documentRevision]);

  if (mode==="disabled") return <p className="inspector-empty">项目知识库尚未启用。双击左侧项目可打开项目设置。</p>;
  const dirty=draft!==undefined && draft!==document?.content;
  const isTopicPlan=!!topic && document?.frontmatter?.topicId===topic && /^topics\/[^/]+\/plan\.md$/i.test(document.path);
  function showTasks() {
    setPreview(false);
    setRecordTopic(topic);setOffset(0);setQuery("");setRevision(value=>value+1);
  }
  const discard=()=>!dirty || confirmAction("放弃未保存的知识库修改？", {confirmLabel:"放弃", danger:true});
  async function open(path:string) {
    if (path===selection) {
      setPreview(true);
      if (!document && documentError) reloadDocument(value=>value+1);
      return;
    }
    if (saving || !await discard()) return;
    setDraft(undefined);
    select(path);
    setPreview(true);
  }
  async function save() {
    if (!document || !dirty || saving) return;
    setSaving(true);
    setDocumentError("");
    try {
      const saved=await request<KnowledgeDocument|null>("/knowledge/document",{method:"PUT",body:{
        project,topicId:topic,path:document.path,content:draft,version:document.version
      }});
      const next = saved ?? await request<KnowledgeDocument>(knowledgeUrl("document",project,topic,{path:document.path}));
      setDocument(prev=>({...next, fullPath: next.fullPath ?? prev?.fullPath}));
      setDraft(undefined);
      setRevision(value=>value+1);
    } catch (e) {
      setDocumentError((e as Error).message);
    } finally {
      setSaving(false);
    }
  }

  const trimmedQuery=query.trim();
  const activeSearch=trimmedQuery.length>0;
  const projectEntries=entries.filter(row=>row.scope==="project");
  const topicEntries=entries.filter(row=>row.scope==="topic");
  const agentEntries=entries.filter(row=>row.scope==="agent");
  const agents=new Map<string,{name:string; entries:KnowledgeEntry[]}>();
  const names=new Map(snapshot?.windows.map(({agent})=>[agent.id,"@"+agent.name]));
  for (const entry of agentEntries) {
    const key=entry.agentId ?? entry.path.split("/")[1];
    if (!agents.has(key)) agents.set(key,{name:names.get(key) ?? entry.owner ?? key,entries:[]});
    agents.get(key)!.entries.push(entry);
  }
  function rows(items:KnowledgeEntry[]) {
    return items.map(entry=><button type="button" key={entry.path} title={[entry.path,entry.theme].filter(Boolean).join(" · ")}
      onClick={()=>open(entry.path)} aria-current={selection===entry.path?"page":undefined}>
      <WorkspaceIcon name="docs"/><span>{entry.title || entry.path.split("/").at(-1)}</span>
    </button>);
  }
  function renderNode(node:KnowledgeFolderNode) {
    return <>{rows(node.files)}{node.folders.map(folder=>{
      const key=(activeSearch?"search:":"browse:")+folder.path;
      const open=folderOpen(key,defaultFolderOpen(folder,activeSearch,recordsOnly));
      return <details className="knowledge-folder"
        data-archived={folder.archived||undefined}
        key={key}
        open={open}
        onToggle={event=>toggleFolder(key,event.currentTarget.open)}>
        <summary title={folder.path+"/"}>
          <span className="knowledge-chevron" aria-hidden="true"><WorkspaceIcon name="right"/></span>
          <WorkspaceIcon name="files"/>
          <span className="knowledge-summary-label">{folder.name}</span>
          <span className="knowledge-count">{folder.totalCount}</span>
        </summary>
        <div className="knowledge-folder-body">{renderNode(folder)}</div>
      </details>;
    })}</>;
  }
  function group(items:KnowledgeEntry[],depth:number,prefix:string) {
    return renderNode(buildKnowledgeTree(items,depth,prefix));
  }
  const sectionKey=(name:string)=>(activeSearch?"search:section:":"browse:section:")+name;
  return <div data-preview={preview} className="docs-workspace knowledge-workspace">
    <nav aria-label="知识库目录">
      <label className="tree-search"><WorkspaceIcon name="search"/><input type="search" value={query} maxLength={200}
        aria-label="搜索知识库" placeholder="搜索关键词或主题" onChange={event=>{setQuery(event.target.value);setOffset(0);}}/></label>
      <div className="tree-options"><label><input type="checkbox" checked={includeArchived}
        onChange={e=>{setHistory(e.target.checked?{project,topic}:undefined);setOffset(0);}}/>包含归档</label></div>
      {topic && <div className="file-actions">{recordsOnly ? <>
        <button type="button" onClick={()=>{setRecordTopic(undefined);setOffset(0);}}>返回全部文档</button>
        <button type="button" disabled={searching} onClick={()=>setRevision(value=>value+1)}>刷新记录</button>
      </> : <button type="button" onClick={showTasks}>成员任务记录</button>}</div>}
      <div className="knowledge-tree">
        {listError?<p role="alert" className="file-error">{listError}</p>:!entries.length?<p role="status" className="file-notice">
          {searching?"正在检索…":query?"没有匹配的知识":recordsOnly?"暂无成员任务记录":"暂无知识库文档"}</p>:recordsOnly ?
          <details className="knowledge-section" open={folderOpen(sectionKey("records"),true)}
            onToggle={event=>toggleFolder(sectionKey("records"),event.currentTarget.open)}>
            <summary><span className="knowledge-chevron" aria-hidden="true"><WorkspaceIcon name="right"/></span>
              <span className="knowledge-summary-label">成员任务记录</span>
              <span className="knowledge-count">{entries.length}</span></summary>
            <div className="knowledge-folder-body">{group(entries,3,"records")}</div>
          </details>:<>
          <details className="knowledge-section" open={folderOpen(sectionKey("project"),true)}
            onToggle={event=>toggleFolder(sectionKey("project"),event.currentTarget.open)}>
            <summary><span className="knowledge-chevron" aria-hidden="true"><WorkspaceIcon name="right"/></span>
              <span className="knowledge-summary-label">项目级</span>
              <span className="knowledge-count">{projectEntries.length}</span></summary>
            <div className="knowledge-folder-body">{projectEntries.length ? group(projectEntries,1,"project") : <p className="knowledge-folder-empty">暂无项目文档</p>}</div>
          </details>
          {topic && <details className="knowledge-section" open={folderOpen(sectionKey("topic"),true)}
            onToggle={event=>toggleFolder(sectionKey("topic"),event.currentTarget.open)}>
            <summary><span className="knowledge-chevron" aria-hidden="true"><WorkspaceIcon name="right"/></span>
              <span className="knowledge-summary-label">当前话题</span>
              <span className="knowledge-count">{topicEntries.length}</span></summary>
            <div className="knowledge-folder-body">{topicEntries.length ? group(topicEntries,2,"topic") : <p className="knowledge-folder-empty">暂无话题文档</p>}</div>
          </details>}
          <details className="knowledge-section" open={folderOpen(sectionKey("agent"),agentEntries.length>0)}
            onToggle={event=>toggleFolder(sectionKey("agent"),event.currentTarget.open)}>
            <summary><span className="knowledge-chevron" aria-hidden="true"><WorkspaceIcon name="right"/></span>
              <span className="knowledge-summary-label">Agent 私有记忆</span>
              <span className="knowledge-count">{agentEntries.length}</span></summary>
            <div className="knowledge-folder-body">
              {agents.size ? [...agents.entries()].map(([id,agent])=>{
                const key=(activeSearch?"search:":"browse:")+"agent/"+id;
                return <details className="knowledge-folder" key={key}
                  open={folderOpen(key,activeSearch||agent.entries.length<=8)}
                  onToggle={event=>toggleFolder(key,event.currentTarget.open)}>
                  <summary title={agent.name}>
                    <span className="knowledge-chevron" aria-hidden="true"><WorkspaceIcon name="right"/></span>
                    <WorkspaceIcon name="files"/>
                    <span className="knowledge-summary-label">{agent.name}</span>
                    <span className="knowledge-count">{agent.entries.length}</span>
                  </summary>
                  <div className="knowledge-folder-body">{group(agent.entries,2,"agent/"+id)}</div>
                </details>;
              }) : <p className="knowledge-folder-empty">暂无私有记忆</p>}
            </div>
          </details>
        </>}
        {recordsOnly && (more || offset>0) && <div className="file-actions">
          <button type="button" disabled={searching || !offset} onClick={()=>setOffset(value=>Math.max(0,value-recordsPageSize))}>上一页</button>
          <button type="button" disabled={searching || !more} onClick={()=>setOffset(value=>value+recordsPageSize)}>下一页</button>
        </div>}
      </div>
    </nav>
    <section className="code-workspace" aria-label="知识库文档">
      <button type="button" className="preview-back ui-button ui-button--ghost" onClick={()=>setPreview(false)}>← 返回列表</button>
      {document && <PreviewTitleBar path={document.fullPath??document.path}
        openFolderRoute={"/knowledge/open-folder?"+new URLSearchParams({project,path:document.path})} onError={setDocumentError}/>}
      {documentError && <p className="file-error" role="alert">{documentError}</p>}
      {draft!==undefined?<textarea className="source-editor" aria-label="知识库 Markdown" value={draft}
        disabled={saving} spellCheck={false} onChange={event=>setDraft(event.target.value)}/>:
        document?<article className="markdown-preview" aria-label="知识库预览"><MarkdownBody content={markdown(document)}
          onTaskRecords={isTopicPlan?showTasks:undefined}/>
          {isTopicPlan && <button className="text-button plan-records-fallback" type="button" onClick={showTasks}>成员任务记录</button>}
        </article>:
        <p className="inspector-empty">{selection&&!documentError?"正在读取…":"选择知识库文档"}</p>}
      {document && <footer className="file-actions">
        {draft===undefined?<button type="button" onClick={()=>setDraft(document.content)}><WorkspaceIcon name="edit"/>编辑</button>:<>
          <button type="button" disabled={!dirty || saving} onClick={()=>void save()}>{saving?"保存中…":"保存"}</button>
          <button type="button" disabled={saving} onClick={async()=>{if (await discard()) setDraft(undefined);}}>取消</button>
        </>}
        {documentError && <button type="button" disabled={saving} onClick={async()=>{
          if (await discard()) {setDraft(undefined);reloadDocument(value=>value+1);}
        }}>重新读取</button>}
      </footer>}
    </section>
  </div>;
}
