import { createContext, useContext } from "react";
import type { AgentSupervision } from "./agentSupervision";
import type { Activity, PlatformTerminalStatus } from "../../store/workbenchStore";

export interface PanePresentation extends AgentSupervision {
  id: string; name: string; engine: string; engineId: string; model?: string; modelTitle?: string; project: string; online: boolean; exitText: string;
  quotaModel?: string | null;
  isLeader?: boolean;
  continuation?: string;
  continuationWait?: string | null;
  workingMs?: number | null;
  workingSince?: string | null;
  platform?: { activity: Activity; status?: PlatformTerminalStatus | null; effort?: string; approval?: string; terminal?: string };
  powerAction?: "start" | "stop";
  inboxState?: string; caption: string; inboxCount: number; ignoreCount: number; canIgnore: boolean;
}
export const PaneContext = createContext<PanePresentation | undefined>(undefined);
export const usePane = () => useContext(PaneContext);
export const PaneViewContext = createContext<{conversation:boolean;showTerminal:()=>void;showConversation:()=>void}|undefined>(undefined);
export const usePaneView = () => useContext(PaneViewContext);
