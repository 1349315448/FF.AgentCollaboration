import { createRoot, type Root } from "react-dom/client";
import { flushSync } from "react-dom";
import { createElement } from "react";
import type { PanePresentation } from "../components/workspace/panePresentation";
import { AgentPane } from "../components/workspace/AgentPane";
import { subscribeTheme, terminalTheme } from "./theme";

interface TerminalHandle { dispose(): void; open(element: HTMLElement): void; loadAddon(addon: FitHandle): void; options: { cursorBlink: boolean; theme: Record<string, string> } }
interface FitHandle { fit(): void }
interface PaneHost {
  root: Root; element: HTMLElement; slot: HTMLElement; presentation?: PanePresentation;
}
interface PaneRuntime extends PaneHost {
  term: TerminalHandle; observer: ResizeObserver;
  socket?: WebSocket; runningTimer?: number; promptTimer?: number; reconnectTimer?: number; fitRaf?: number;
}
declare const Terminal: new(options: object) => TerminalHandle;
declare const FitAddon: { FitAddon: new() => FitHandle };

// One runtime per window ID, including windows outside the currently selected topic.
export const panes = new Map<string, PaneRuntime>();
subscribeTheme(() => {
  const theme = terminalTheme();
  for (const {term} of panes.values()) term.options.theme = theme;
});
export function mountTerminal(container: HTMLElement) {
  const element = document.createElement("article");
  element.className = "pane";
  const root = createRoot(element);
  const host = { root, element, slot: container };
  renderPane(host);
  const term = new Terminal({
    fontFamily: '"Cascadia Mono", Consolas, "Microsoft YaHei UI", monospace',
    fontSize: 13, cursorBlink: true, scrollback: 4000, minimumContrastRatio: 4.5,
    theme: terminalTheme(),
    windowsPty: { backend: "conpty" }
  });
  const fit = new FitAddon.FitAddon();
  term.loadAddon(fit);
  const viewport = element.querySelector<HTMLElement>(".terminal-viewport")!;
  term.open(viewport);
  return { ...host, term, fit, viewport };
}

function renderPane(host: PaneHost) {
  const { element, slot, presentation } = host;
  flushSync(() => host.root.render(createElement(AgentPane, {element, slot, presentation})));
}
export function movePane(host: PaneHost, slot: HTMLElement) {
  if (host.slot === slot) return;
  host.slot = slot;
  renderPane(host);
}
export function presentPane(host: PaneHost, next: PanePresentation) {
  const previous = host.presentation;
  if (previous && (Object.keys(next) as (keyof PanePresentation)[]).every(key => previous[key] === next[key])) return;
  host.presentation = next;
  renderPane(host);
}
export function removeMissingWindows(ids: Set<string>) {
  for (const [id, pane] of panes) {
    if (ids.has(id)) continue;
    panes.delete(id);
    clearTimeout(pane.runningTimer);
    clearTimeout(pane.promptTimer);
    clearTimeout(pane.reconnectTimer);
    if (pane.fitRaf) cancelAnimationFrame(pane.fitRaf);
    clearTimeout(pane.reconnectTimer);
    pane.observer.disconnect();
    const socket = pane.socket;
    pane.socket = undefined;
    socket?.close();
    pane.term.dispose();
    pane.root.unmount();
    pane.element.remove();
  }
}
