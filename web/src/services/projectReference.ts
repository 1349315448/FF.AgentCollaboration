import { navigation } from "./navigation";
import { selectedTopicId } from "../store/workbenchStore";

type Composer={topic:string;project:string;insert:(path:string)=>boolean};
let active:Composer|undefined;
export function bindReference(composer:Composer) {
  active=composer;
  return ()=>{if(active===composer)active=undefined;};
}

export function relativeFile(value:string) {
  const path=value.replaceAll("\\","/");
  if(/[:\x00-\x1f\x7f]/.test(path)||path.split("/").some(p=>!p||p==="."||p===".."))return;
  return path;
}

export function referenceFile(project:string,value:string) {
  const path=relativeFile(value);
  if(!path || !active || active.topic!==selectedTopicId || active.project!==project || !active.insert(path))return false;
  navigation.showWorkspaceSurface("chat");
  navigation.toggleInspector();
  return true;
}
