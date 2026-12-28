import { useSyncExternalStore } from "react";
import { projectKey } from "../services/navigation";
import type { Federation } from "../components/federation/Federation";
import type { KnowledgeMode } from "../services/knowledge";
import type { TeamProposal } from "../services/teamProposals";

export type Activity = "offline" | "idle" | "starting" | "waking" | "reading" | "working" | "waiting" | "finished";
export interface Topic { id: string; name: string; project: string; status: string; activity: Activity; goal?: string; finishSummary?: string; leaderWindowId?: string|null; enabledScheduleCount?:number }
export interface Agent { role?: string|null; id: string; name: string; topicId: string; engine: string; model?: string|null; sessionModel?:string|null; online: boolean; project: string; autoReceive: boolean; autoBatch?:boolean; receiveMode?: "queued" | "immediate"; supportsImmediateReceive?:boolean; isLeader?: boolean; dedicatedReadOnly?: boolean; allowSecretManage?:boolean; allowSecretAccess?:boolean }
type AgentModel = Pick<Agent,"sessionModel"|"model"|"online">;
export function modelLabel(agent?: AgentModel) {
  const raw = agent?.online && agent.sessionModel ? agent.sessionModel : agent?.model;
  if (!raw) return undefined;
  const trimmed = raw.trim();
  if (trimmed.startsWith("[") && trimmed.endsWith("]")) {
    try {
      const parsed = JSON.parse(trimmed);
      if (Array.isArray(parsed) && parsed.every(x => typeof x === "string")) {
        const clean = parsed.map(x => x.trim()).filter(Boolean);
        if (clean.length) return clean.join(" · ");
      }
    } catch { /* Fall back to the raw saved label. */ }
  }
  return trimmed;
}
export function modelTitle(agent?: AgentModel) {
  const model = modelLabel(agent);
  return model ? (agent?.online && agent.sessionModel ? "当前会话模型 · " : "已保存模型 · ") + model : undefined;
}
export interface Message { id: string; state: string; from: string; source?:string; fromTopic?: string; acknowledged?: boolean; text: string; files: string[]; document?: string|null; nativeOffer?: string|null; replyTo?: string|null; finalReply?: boolean|null; retryCount?:number; stalledReason?:string|null }
export interface PlatformApproval { id:string; tool:string; detail:string; canAllowAlways:boolean; requiresExplicitConsent:boolean }
export interface PlatformTerminalStatus {
  phase?: "requesting" | "thinking" | "tool" | "working" | "stalled" | "reconnecting" | "disconnected" | null;
  detail?: string | null; toolCount: number; used: number; size: number;
  pendingApproval?: PlatformApproval | null; canSteer?: boolean; hasModelOptions?: boolean; hasEffortOptions?: boolean;
}
export interface WindowView { agent: Agent; activity: Activity; inbox: Message[]; terminal?: string; exitCode?: number; wakeError?: string; continuation?:string; continuationWait?:string|null; workingMs?: number | null; workingSince?: string | null; platformStatus?: PlatformTerminalStatus | null; deliveryWait?:string|null; canMergeBatch?: boolean; backgroundWorking?:boolean }
export interface TimelineEntry { id: string; source?:string; state: string; from: string; to: string; summary: string; acknowledged?: boolean; createdAt?: string; hasDocument?:boolean; workState?:string|null }
export interface HandoffRoute { id: string; source: string; target: string; state: string; acknowledged: boolean; sourceTopic?:string|null; targetTopic?:string|null; post?:string|null }
export interface GroupPair { first:string; second:string; firstMembers?:string[]; secondMembers?:string[]; firstMode?:string; secondMode?:string }
export interface WorkbenchAlert {
  id:string; kind:"approval"|"interrupt"|"reply"|"completed"; project:string;
  topicId:string; topicName:string; sender:string; title:string; messageId:string; createdAt:string;
}
export interface Snapshot { alerts?:WorkbenchAlert[]; project?: string; projects: string[]; topics: Topic[]; windows: WindowView[]; timelineTopic?: string; timeline: TimelineEntry[]; recentHandoffs?: HandoffRoute[]; federation?: Federation; knowledgeModes?: Record<string,KnowledgeMode>; teamProposals?: TeamProposal[];groupLinks?:GroupPair[]; version?:string }
export interface Layout {
  chatRatio?: number;
  activeWindowId: string | null; openedIds: string[];
  focusedWindowId: string | null;
  workspaceMode: "chat" | "workstation" | "tiles";
  workspaceSurface: "chat" | "terminal";
  workstationFocusedId: string | null;
  tilesChatHidden: boolean;
  agentInspectorOpen: boolean; agentInspectorRatio: number;
}
export interface ProjectTotals { topics: number; agents: number; unread: number; activity: Activity; starting: number; working: number; idle: number; offline: number }

export let snapshot: Snapshot | undefined;
export let selectedTopicId: string | undefined;
export let switchingTopic = false;
export let layout: Layout;
export let selectedProject: string | undefined;
export let mentionShortcut = "Alt+Shift+A";
// 语音只改变发起页，不能改写所有页面共用的当前项目。
let voiceProject:string|undefined;
export function pinVoiceProject(path?:string){voiceProject=path;}
export function setSnapshot(value: Snapshot) {
  if(voiceProject&&!value.projects.includes(voiceProject))voiceProject=undefined;
  snapshot=voiceProject?{...value,project:voiceProject}:value;
}
export function setSelectedProjectPath(value: string) { selectedProject = value; }
export function setMentionShortcut(value: string) { mentionShortcut = value; }
export function setTopic(id: string | undefined, next: Layout) { selectedTopicId = id; layout = next; }
export function setTopicSwitching(value: boolean) { switchingTopic = value; }
export function canSendChat(id: string) {
  return !switchingTopic && selectedTopicId === id && snapshot?.topics.some(topic=>topic.id===id && topic.status==="active")===true;
}

// Native dialogs also change state on Escape and light dismiss. Read their live state.
export function isDialogOpen(id?: string) {
  if (!id) return !!document.querySelector("dialog[open]");
  const dialog = document.getElementById(id);
  return dialog instanceof HTMLDialogElement && dialog.open;
}

function buildFrame() {
  const totals = new Map<string,ProjectTotals>();
  const rosters = new Map<string,{ project: string; members: WindowView[]; unread: number }>();
  for (const path of snapshot?.projects ?? []) {
    totals.set(projectKey(path), { topics:0, agents:0, unread:0, starting:0, working:0, idle:0, offline:0, activity:"idle" });
  }
  for (const topic of snapshot?.topics ?? []) {
    const key = projectKey(topic.project), total = totals.get(key);
    rosters.set(topic.id,{ project:key, members:[], unread:0 });
    if (total) {
      total.topics++;
      // 开机中的小组既不算进行中，也不把项目灯压成待命。
      if (topic.activity === "working") total.activity = "working";
      else if (topic.activity === "waiting" && total.activity !== "working") total.activity = "waiting";
      else if (topic.activity === "reading" && (total.activity === "idle" || total.activity === "starting")) total.activity = "reading";
      else if (topic.activity === "starting" && total.activity === "idle") total.activity = "starting";
    }
  }
  for (const view of snapshot?.windows ?? []) {
    const roster = rosters.get(view.agent.topicId);
    if (!roster) continue;
    const unread = view.inbox.filter(item => item.state === "pending" || item.state === "delivery_uncertain").length;
    roster.members.push(view);
    roster.unread += unread;
    const total = totals.get(roster.project);
    if (!total) continue;
    total.agents++;
    total.unread += unread;
    if (unread && total.activity === "idle") total.activity = "waiting";
    if (view.activity === "idle" && !view.backgroundWorking) total.idle++;
    else if (view.activity === "offline") total.offline++;
    else if (view.activity === "starting" || view.activity === "waking") total.starting++;
    else total.working++;
  }
  const activeTile = layout?.activeWindowId && layout.openedIds.includes(layout.activeWindowId) ? layout.activeWindowId : null;
  const selectedAgentId = layout?.workspaceMode === "workstation" ? layout.workstationFocusedId : layout?.focusedWindowId ?? activeTile;
  return { snapshot, selectedTopicId, selectedAgentId, switchingTopic, topic:snapshot?.topics.find(t => t.id === selectedTopicId), totals, rosters,
    workspaceMode: layout?.workspaceMode, workspaceSurface:layout?.workspaceSurface,
    workstationFocusedId:layout?.workstationFocusedId, tilesChatHidden:layout?.tilesChatHidden,
    openedIds: layout?.openedIds ?? [],
    inspectorOpen:layout?.agentInspectorOpen===true,
    inspectorWide:(layout?.agentInspectorRatio??.32)>.52 };
}
let frame = buildFrame();
export function displayedSnapshot(){return frame.snapshot;}
const listeners = new Set<() => void>();
function subscribe(listener: () => void) { listeners.add(listener); return () => { listeners.delete(listener); }; }
function read() { return frame; }
export function publishFrame() {
  frame = buildFrame();
  listeners.forEach(listener => listener());
}
export function useWorkbench() { return useSyncExternalStore(subscribe, read); }
export function useInspectorOpen() { return useSyncExternalStore(subscribe,()=>frame.inspectorOpen); }
