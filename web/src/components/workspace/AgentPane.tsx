import { showPaneTerminal } from "../../services/paneCommands";
import { useLayoutEffect, useState } from "react";
import { PaneContext, PaneViewContext, type PanePresentation } from "./panePresentation";
import { PaneHeader } from "./PaneHeader";
import { InboxBanner } from "./InboxBanner";
import { TerminalMount } from "./TerminalMount";
import { PaneComposer } from "./PaneComposer";
import { PaneToolbar } from "./PaneToolbar";

interface Props { element: HTMLElement; slot: HTMLElement; presentation?: PanePresentation; revealId?: number }
export function AgentPane({element, slot, presentation, revealId}: Props) {
  const [preferTerminal,setPreferTerminal]=useState(false);
  const platform=!!presentation?.platform;
  const conversation=platform && !preferTerminal;
  const showTerminal=()=>{
    setPreferTerminal(true);
    requestAnimationFrame(()=>showPaneTerminal.request(element));
  };
  useLayoutEffect(() => {
    if (element.parentElement !== slot) slot.append(element);
  }, [element,slot]);
  return (
    <PaneContext.Provider value={presentation}>
      <PaneViewContext.Provider value={platform?{conversation,showTerminal,showConversation:()=>setPreferTerminal(false)}:undefined}>
      <PaneHeader />
      <InboxBanner />
      <TerminalMount revealId={revealId} />
      <div className="pane-input-panel">
        <PaneComposer />
        <PaneToolbar />
      </div>
      <details className="saved-editor-draft" hidden>
        <summary>查看暂存草稿</summary>
        <textarea aria-label="暂存的原文，可复制回终端" rows={2} readOnly />
        <button type="button" className="text-button">清除副本</button>
      </details>
      <p className="pane-error form-error" role="alert" hidden></p>
      </PaneViewContext.Provider>
    </PaneContext.Provider>
  );
}
