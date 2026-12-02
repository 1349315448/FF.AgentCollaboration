import { createContext, useContext } from "react";
import type { AgentSupervision } from "./agentSupervision";

export interface PanePresentation extends AgentSupervision {
  id: string; name: string; engine: string; model?: string; project: string; online: boolean; exitText: string;
  isLeader?: boolean;
  continuation?: string;
  workingMs?: number | null;
  workingSince?: string | null;
  powerAction?: "start" | "stop";
  inboxState?: string; caption: string; inboxCount: number; ignoreCount: number; canIgnore: boolean;
}
export const PaneContext = createContext<PanePresentation | undefined>(undefined);
export const usePane = () => useContext(PaneContext);
