function ratio(value, fallback, min, max) {
  return Number.isFinite(value) ? Math.max(min, Math.min(max, value)) : fallback;
}

export function workspacePreferences(saved) {
  const previousCode = saved?.workspaceMode === "code";
  const workspaceMode = saved?.workspaceMode === "tiles" ? "tiles" : saved?.workspaceMode === "chat" ? "chat" : "workstation";
  const previousRatio = previousCode && Number.isFinite(saved?.codeAgentRatio) ? 1 - saved.codeAgentRatio : saved?.agentInspectorRatio;
  const legacyTerminal = previousCode ? !saved.codeAgentHidden : !!saved?.openedIds?.length;
  return {
    workspaceMode,
    tilesChatHidden: saved?.tilesChatHidden === true,
    workspaceSurface: saved?.workspaceSurface === "terminal" || !saved?.workspaceSurface &&
      legacyTerminal ? "terminal" : "chat",
    agentInspectorOpen: previousCode || saved?.agentInspectorOpen === true,
    agentInspectorRatio: ratio(previousRatio, .32, .22, .9)
  };
}

export function activeTerminal(ids, layout) {
  return [layout.focusedWindowId, layout.activeWindowId].find(id=>ids.includes(id)) ?? ids[0];
}

// The last active terminal can still be set after an explicit return to the office.
export function restoredWorkstation(saved, ids) {
  const id = saved?.workstationFocusedId;
  return saved?.workspaceMode === "workstation" && ids.includes(id) ? id : null;
}

export const terminalTileLimit = 9;

export function terminalTiles(opened, width, height, active) {
  const gap = 8;
  const minimumHeight = 180;
  const rows = Math.min(3, Math.max(1, Math.floor((height - gap) / (minimumHeight + gap))));
  // 双栏给终端保留 240px 可用宽度及边框空间，三栏留出更宽的阅读区。
  const twoColumnsWidth = 2 * 244 + 3 * gap;
  const threeColumnsWidth = 3 * 300 + 4 * gap;
  const availableColumns = width < twoColumnsWidth ? 1 : width < threeColumnsWidth ? 2 : 3;
  const stackedPair = opened.length === 2 && rows >= 2;
  const preferredColumns = stackedPair ? 1 : opened.length > 4 ? 3 : 2;
  const columns = Math.min(availableColumns, preferredColumns, opened.length || 1);
  const visible = opened.slice(0, Math.min(terminalTileLimit, rows * columns));
  if (opened.includes(active) && !visible.includes(active)) visible[visible.length - 1] = active;
  return { columns, visible };
}
