import {composeChat} from "./chatCommands";
import type {ChatFlight} from "../components/chat/chatModel";
import type { Activity } from "../store/workbenchStore";

export const activityLabels: Record<Activity,string> = { offline:"离线", idle:"待命", starting:"开机中", waking:"正在唤醒", reading:"正在查看信息", working:"进行中", waiting:"需要处理", finished:"已结束" };
export function projectKey(path: string) {
  return path.startsWith("/") ? path.replace(/\/+$/, "") || "/" :
    path.replaceAll("/", "\\").replace(/\\+$/, "").toLowerCase();
}
export function remoteOnline(remote:{status:string;connected:boolean;online:boolean}) {
  return remote.status==="approved" && remote.connected && remote.online;
}

export function peerPresence(online:boolean, connected?:boolean) {
  return connected===false ? "断联" : online ? "在线" : "离线";
}

export function peerAgentPresence(online:boolean, connected?:boolean, activity?:Activity|null) {
  const connectedOnline=online && connected!==false;
  const state:Activity=connectedOnline ? activity ?? "idle" : "offline";
  return {activity:state,label:state==="idle" || state==="offline" ? peerPresence(state==="idle",connected) : activityLabels[state]};
}

export interface NavigationActions {
  playChatFlight(post:ChatFlight):void;
  selectProject(path:string):Promise<void>;
  addProject():void;
  removeProject(path:string):void;
  addTopic(path:string):void;
  switchTopic(id:string):Promise<void>;
  voiceTopic(id:string,signal:AbortSignal):Promise<boolean>;
  editTopic(id:string):void;
  archiveTopic(id:string):void;
  removeTopic(id:string):void;
  selectAgent(topicId:string,id:string):void;
  configureAgent(id:string):void;
  powerAgent(id:string):Promise<void> | undefined;
  showAgentHistory(id:string):void;
  removeAgent(id:string):void;
  addAgent(topicId?:string):void;
  toggleRail():void;
  toggleInspector():void;
  openInspector():void;
  setInspectorWide(value:boolean):void;
  setWorkspaceMode(mode:"chat"|"workstation"|"tiles"):void;
  expandAllTiles():void;
  showWorkspaceSurface(surface:"chat"|"terminal"):void;
  toggleTilesChat():void;
  focusWorkstation(id:string):void;
  returnToWorkstations():void;
}
// Installed once after the host DOM exists and before publishing the first snapshot.
export const navigation = {} as NavigationActions;

export async function openChatRecipient(topic:string,keys:string[],unavailable:()=>void) {
  await navigation.switchTopic(topic);
  const accepted=composeChat(topic,{kind:"recipient",keys});
  if (!accepted) unavailable();
  return accepted;
}

// A topic switch waits for the first chat read, independently of background refreshes.
export const chatReads = new Map<string, {
  initial: Promise<boolean>;
  readonly showFailure:boolean;
  scheduleRetry:()=>void;
  settle: () => Promise<boolean>;
  refresh: (showIndicator?: boolean, manual?: boolean) => Promise<boolean>;
}>();
