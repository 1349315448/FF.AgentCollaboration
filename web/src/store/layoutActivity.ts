import {command,fact} from "./channel";
import type {ChatFileSelection} from "../components/inspector/ChatFilePreview";
import type {MobileSurface} from "../components/layout/MobileNavigation";

export const mobileSurfaceCommand=command<MobileSurface>();
export const taskWorkspacesChanged=fact();
type InspectorRequest=
  | {kind:"section";section:"files"|"changes"|"docs"|"knowledge"}
  | {kind:"document";topic:string;id:string}
  | {kind:"file";project:string;path:string;line?:number}
  | {kind:"attachments";selection:ChatFileSelection};
const inspector=command<InspectorRequest>();
const opened=fact<InspectorRequest["kind"]>();
export const bindInspector=inspector.bind;
export const onInspectorOpened=opened.subscribe;
export function openInspectorView(target:InspectorRequest){
  if(!inspector.request(target))return false;
  opened.publish(target.kind);
  return true;
}
