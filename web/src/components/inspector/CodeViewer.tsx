import { lazy, Suspense, useCallback, useEffect, useState, type CSSProperties } from "react";
import { request } from "../../services/api";
import { confirmAction } from "../../services/feedback";
import { copyText } from "../../services/clipboard";
import { layout, selectedTopicId, snapshot } from "../../store/workbenchStore";
import { activeTerminal } from "../../runtime/workspaceModes.js";
import { WorkspaceIcon } from "../layout/WorkspaceIcon";
import { FileTreeView } from "./FileTreeView";
import { InspectorDivider } from "./InspectorDivider";
import { useGitWorkspace } from "./gitWorkspace";
import { PreviewTitleBar, formatLocalPath } from "./PreviewTitleBar";
import { dirty, fileUrl, useEditor, workspaceUrl, type FileTab } from "./workspaceFiles";

const RichPreview = lazy(()=>import("./RichPreview"));
const CodeText = lazy(()=>import("./CodeText"));
const MarkdownBody = lazy(()=>import("./MarkdownBody").then(m=>({default:m.MarkdownBody})));
function currentAgent() {
  const members=snapshot?.windows.filter(w=>w.agent.topicId===selectedTopicId)??[];
  if (!layout) return;
  const ids=members.map(w=>w.agent.id);
  const id=activeTerminal(ids,layout);
  return members.find(w=>w.agent.id===id)?.agent;
}
function normalizeEdit(text:string, previous:string) {
  if (!previous.includes("\r")) return text;
  const normalized=previous.replace(/\r\n?/g,"\n");
  let start=0, end=normalized.length, nextEnd=text.length;
  while (start<end && start<nextEnd && normalized[start]===text[start]) start++;
  while (end>start && nextEnd>start && normalized[end-1]===text[nextEnd-1]) {end--;nextEnd--;}
  // 浏览器统一把换行呈现为 LF。只对本次新输入的片段应用附近的换行符。
  let raw=0;
  const advance=(from:number,to:number)=>{
    for(let i=from;i<to;i++) { if(previous[raw]==="\r" && previous[raw+1]==="\n") raw++; raw++; }
  };
  advance(0,start);
  const prefix=previous.slice(0,raw);
  advance(start,end);
  const ending=previous.slice(raw).match(/\r\n|\r|\n/)?.[0]??previous.match(/\r\n|\r|\n/)?.[0]??"\n";
  return prefix+text.slice(start,nextEnd).replaceAll("\n",ending)+previous.slice(raw);
}
export default function CodeViewer({project,reveal}:{project:string;reveal?:{path:string;sequence:number;line?:number}}) {
  const git=useGitWorkspace();
  const {tab,session}=useEditor(project);
  const active=tab?.path??"", file=tab?.file;
  const [preview,setPreview]=useState(false);
  const [treeOpen,showTree]=useState(true), [notice,setNotice]=useState("");
  const [treeWidth,setTreeWidth]=useState(()=>Math.max(160,Math.min(480,Number(localStorage.getItem("ff-file-tree-width"))||248)));
  const [selectedDir,setSelectedDir]=useState<string|null>(null);
  const [,setLayoutTick]=useState(0);
  useEffect(()=>{
    const update=()=>setLayoutTick(n=>n+1);
    const onFocus=(event:FocusEvent)=>{if(event.target instanceof Element && event.target.closest(".terminal-surface")) update();};
    window.addEventListener("ff:layout-changed",update);
    document.addEventListener("focusin",onFocus);
    return ()=>{window.removeEventListener("ff:layout-changed",update);document.removeEventListener("focusin",onFocus);};
  },[]);
  const agent=currentAgent();
  const open=useCallback(async(path:string)=>{
    try {
      if (!await session.open(path)) return;
      setSelectedDir(null);
      setNotice("");
      setPreview(true);
    } catch(e){setNotice((e as Error).message);}
  },[session]);
  useEffect(()=>{
    if (!reveal) return;
    showTree(true);
    void open(reveal.path);
  },[reveal,open]);
  async function sendPath() {
    const target=currentAgent();
    if (!target?.online || !file) return;
    try {
      // Agent 可以有自己的工作目录；跨目录时使用完整路径，插入后保留原生输入行。
      const path=target.project===project?file.path:project.replaceAll("\\","/").replace(/\/+$/,"")+"/"+file.path;
      const text=(/\s/.test(path)?'"'+path+'"':path)+" ";
      await request("/windows/"+target.id+"/input",{method:"POST",body:{text}});
      setNotice("已插入 @"+target.name+" 的输入行");
    } catch(e){setNotice((e as Error).message);}
  }
  async function reload(item:FileTab) {
    if (!dirty(item) || await confirmAction("重新读取会放弃当前草稿，继续？", {confirmLabel:"重新读取", danger:true})) await session.load(item.path);
  }
  const titleRelPath = selectedDir ?? (tab ? active : "");
  const titleFullPath = formatLocalPath(project, titleRelPath);
  const titleOpenRoute = workspaceUrl("open-folder", { project, path: titleRelPath });
  return <div className="files-workbench" data-preview={preview} data-tree={treeOpen} style={{"--file-tree-width":treeWidth+"px"} as CSSProperties} onKeyDown={e=>{
    if (e.key.toLowerCase()==="s" && (e.ctrlKey||e.metaKey)) {e.preventDefault();if(tab && dirty(tab)) void session.save(tab).then(git.refresh);}
  }}>
    <FileTreeView {...{project,open,reveal}} onSelectDirectory={dir=>{setSelectedDir(dir);setNotice("");}} selectedDir={selectedDir} active={active} version={git.version}/>
    {tab?.saving && <div className="file-notice file-saving" role="status">正在保存，请稍后再切换文件。</div>}
    {treeOpen && <InspectorDivider label="文件列表宽度" width={treeWidth} storageKey="ff-file-tree-width" onResize={setTreeWidth}/>}
    <div className="code-workspace">
    <button type="button" className="preview-back ui-button ui-button--ghost" onClick={()=>setPreview(false)}>← 返回文件</button>
    <PreviewTitleBar path={titleFullPath} openFolderRoute={titleOpenRoute} onError={setNotice}
      leading={<button className="inspector-icon tree-toggle" aria-label={treeOpen?"收起文件树":"展开文件树"} aria-expanded={treeOpen} title={treeOpen?"收起文件树":"展开文件树"} onClick={()=>showTree(v=>!v)}><WorkspaceIcon name="rail"/></button>}>
      {tab && dirty(tab) && <span className="dirty-dot" aria-label="有未保存的修改"/>}
    </PreviewTitleBar>
    {!tab?<p className="inspector-empty">选择项目文件以查看内容</p>:<>
      {tab.error && <div role="alert" className="file-error">{tab.error} <button onClick={()=>reload(tab)}>重新读取</button></div>}
      {!file?(!tab.error && <p className="inspector-empty">正在读取…</p>):file.kind==="text"?
        tab.draft!==undefined?<textarea aria-label="编辑文件内容" className="source-editor" spellCheck={false} value={tab.draft} disabled={tab.saving||tab.loading}
          onChange={e=>session.update(active,{draft:normalizeEdit(e.target.value,tab.draft??"")})}/>:
        <Suspense fallback={<p className="inspector-empty">正在打开…</p>}>{/\.md$/i.test(active) && !(reveal?.path===active && reveal.line)
          ?<article className="markdown-preview"><MarkdownBody content={file.content??""}/></article>:<CodeText path={active} content={file.content??""} reveal={reveal?.path===active?reveal:undefined}/>}</Suspense>
        :<Suspense fallback={<p className="inspector-empty">正在加载预览…</p>}><RichPreview key={active+file.mtimeUtc} file={file} url={"/api"+fileUrl(project,active)+"&raw=true&v="+encodeURIComponent(file.mtimeUtc)}/></Suspense>}
      {file && <div className="file-actions">
        <button title="复制相对路径" onClick={async()=>{try {await copyText(active);setNotice("已复制相对路径");} catch {setNotice("浏览器未允许复制路径");}}}><WorkspaceIcon name="copy"/>复制路径</button>
        <button disabled={!agent?.online} title={agent?"插入 @"+agent.name+" 的输入行":"当前话题没有 Agent"} onClick={sendPath}><WorkspaceIcon name="send"/>发给当前 Agent</button>
        {file.kind==="text" && (tab.draft===undefined?<button onClick={()=>session.update(active,{draft:file.content??""})}><WorkspaceIcon name="edit"/>编辑</button>:<>
          <button disabled={tab.saving} onClick={async()=>{if (!dirty(tab) || await confirmAction("放弃未保存的修改？", {confirmLabel:"放弃", danger:true})) {if(tab.conflict) await session.load(active);else session.update(active,{draft:undefined});}}}>取消</button>
          <button disabled={!dirty(tab)||tab.saving||tab.loading||tab.conflict} onClick={()=>void session.save(tab).then(git.refresh)}>{tab.saving?"保存中…":"保存"}</button>
        </>)}
      </div>}
    </>}
    {notice && <div role="status" className="file-notice">{notice}</div>}
    </div>
  </div>;
}
