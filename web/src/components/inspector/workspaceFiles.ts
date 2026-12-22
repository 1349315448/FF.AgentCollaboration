import { request } from "../../services/api";
import { confirmAction } from "../../services/feedback";
import { pageRetired } from "../../services/workbenchPage";
import { useSyncExternalStore } from "react";

export interface FileView { path:string; fullPath?:string; kind:"text"|"image"|"video"|"binary"|"large"|"ppt"|"excel"|"pdf"|"legacy-ppt"; size:number; content?:string; mtimeUtc:string }
export interface FileTab { path:string; file?:FileView; draft?:string; loading?:boolean; saving?:boolean; conflict?:boolean; error?:string }

const sessions = new Map<string, EditorSession>();
export function workspaceUrl(route:string, params:Record<string,string>) {
  return "/workspace/" + route + "?" + new URLSearchParams(params);
}
export function fileUrl(project:string, path:string) { return workspaceUrl("file", {project,path}); }
export function dirty(tab:FileTab) { return tab.draft !== undefined && tab.draft !== tab.file?.content; }

// 保存期间切换话题时，结果依然归原项目；只接受当前文件最近一次读取的结果。
class EditorSession {
  state?:FileTab;
  private listeners = new Set<() => void>();
  private loadId=0;
  constructor(readonly project:string) {}
  subscribe = (fn:() => void) => { this.listeners.add(fn); return () => { this.listeners.delete(fn); }; };
  read = () => this.state;
  private set(state:FileTab) { this.state=state; this.listeners.forEach(fn => fn()); }
  update(path:string, fields:Partial<FileTab>) {
    if (this.state?.path===path) this.set({...this.state,...fields});
  }
  async open(path:string) {
    const previous=this.state;
    if (previous?.path===path) return true;
    if (previous?.saving) return false;
    if (previous && dirty(previous)) {
      if (!await confirmAction("切换文件会放弃未保存的修改，继续？", {confirmLabel:"放弃修改", danger:true})) return false;
      if (this.state!==previous) return false;
    }
    this.set({path,loading:true});
    void this.load(path);
    return true;
  }
  async load(path:string) {
    if (this.state?.path!==path) return;
    const key=++this.loadId;
    this.update(path,{error:undefined,loading:true});
    try {
      const file = await request<FileView>(fileUrl(this.project,path));
      if (this.loadId === key) this.update(path,{file,draft:undefined,conflict:false,loading:false});
    } catch (e) { if (this.loadId === key) this.update(path,{error:(e as Error).message,loading:false}); }
  }
  async save(tab:FileTab) {
    if (!dirty(tab) || !tab.file || tab.loading || tab.saving || tab.conflict) return;
    this.update(tab.path,{saving:true,error:undefined});
    try {
      const file = await request<FileView>("/workspace/file", {method:"PUT",body:{
        project:this.project,path:tab.path,content:tab.draft,expectedMtimeUtc:tab.file.mtimeUtc
      }});
      this.update(tab.path,{file,draft:undefined,saving:false,conflict:false});
    } catch (e) { this.update(tab.path,{error:(e as Error).message,saving:false,conflict:(e as {status?:number}).status === 409}); }
  }
}
function editor(project:string) {
  let entry = sessions.get(project);
  if (!entry) { entry = new EditorSession(project); sessions.set(project,entry); }
  return entry;
}
export function useEditor(project:string) {
  const session = editor(project);
  return {session,tab:useSyncExternalStore(session.subscribe,session.read)};
}
window.addEventListener("ff:recover-drafts", event => {
  const recovery = (event as CustomEvent<Document>).detail;
  for (const session of sessions.values()) {
    const tab=session.state;
    if (tab && dirty(tab)) {
      const title = recovery.createElement("h2");
      title.textContent = session.project + " / " + tab.path;
      const content = recovery.createElement("pre");
      content.textContent = tab.draft!;
      recovery.body.append(title, content);
    }
  }
});
window.addEventListener("beforeunload", event => {
  if (!pageRetired && [...sessions.values()].some(s => s.state && dirty(s.state))) { event.preventDefault(); event.returnValue=""; }
});
