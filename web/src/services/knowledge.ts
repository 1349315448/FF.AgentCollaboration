import { projectKey } from "./navigation";
import { fullControlWorkbench } from "./workbenchPage";

export const knowledgeModes = {
  disabled: "暂不启用",
  shared: "共享提交",
  local_only: "仅本机私有"
} as const;

export type KnowledgeMode = keyof typeof knowledgeModes;
export const newProjectKnowledgeMode: KnowledgeMode = "local_only";

export const knowledgeUiLocal = fullControlWorkbench;

export function knowledgeModeFor(modes: Record<string, KnowledgeMode> | undefined, project?: string, fallback: KnowledgeMode = "disabled") {
  if (!project || !modes) return fallback;
  const key = projectKey(project);
  return modes[project] ?? Object.entries(modes).find(([path]) => projectKey(path) === key)?.[1] ?? fallback;
}
