import { useCallback, useEffect, useState } from "react";
import { useMobileViewport } from "./services/mobileViewport";
import { TopBar } from "./components/layout/TopBar";
import { MobileNavigation,MobileTopics,type MobileSurface } from "./components/layout/MobileNavigation";
import { WorkspaceLayout } from "./components/workspace/WorkspaceLayout";
import { InspectorShell } from "./components/inspector/InspectorShell";
import { GitWorkspace } from "./components/inspector/gitWorkspace";
import { EmptyWorkspace } from "./components/workspace/EmptyWorkspace";
import { GlobalIsland } from "./components/GlobalIsland";
import { GroupChat } from "./components/chat/GroupChat";
import { AgentConfigDialog } from "./components/dialogs/AgentConfigDialog";
import { TopicDialog } from "./components/dialogs/TopicDialog";
import { NewAgentDialog } from "./components/dialogs/NewAgentDialog";

import { SetupDialog } from "./components/dialogs/SetupDialog";
import { SettingsDrawer } from "./components/dialogs/SettingsDrawer";
import { FolderDialog } from "./components/dialogs/FolderDialog";
import { MentionPickerPopover } from "./components/dialogs/MentionPickerPopover";
import { ShortcutsDialog } from "./components/dialogs/ShortcutsDialog";
import { FilesDialog } from "./components/dialogs/FilesDialog";
import { PreviewDialog } from "./components/dialogs/PreviewDialog";
import { FederationDialog } from "./components/federation/Federation";
import { GroupCollaborationDialog } from "./components/federation/GroupCollaboration";
import { ConfirmDialog, Toast } from "./components/common/ConfirmDialog";
import { navigation } from "./services/navigation";

export function App() {
  const [target,setTarget]=useState<{topic:string;id:string}>();
  const [mobileSurface,setMobileSurface]=useState<MobileSurface>("chat");
  const [sentApplication,setSentApplication]=useState<{topic:string;id:string}>();
  const mobile=useMobileViewport();
  const openMobileSettings = useCallback(()=>setMobileSurface("settings"),[]);
  useEffect(()=>{
    const onSurface=(event:Event)=>{
      const next=(event as CustomEvent<MobileSurface>).detail;
      if (next==="chat" || next==="terminal" || next==="topics" || next==="settings") setMobileSurface(next);
    };
    window.addEventListener("ff:mobile-surface",onSurface);
    return ()=>window.removeEventListener("ff:mobile-surface",onSurface);
  },[]);
  function toggleInspector() {
    if (mobile && (mobileSurface==="topics" || mobileSurface==="settings")) {
      navigation.showWorkspaceSurface("chat");
      setMobileSurface("chat");
      navigation.openInspector();
    } else navigation.toggleInspector();
  }
  function showApplication(topic:string,id:string) {
    void navigation.switchTopic(topic).then(()=>{
      setMobileSurface("chat");
      navigation.showWorkspaceSurface("chat");
      setSentApplication({topic,id});
    });
  }
  return (
    <GitWorkspace>
      <div id="topic-shell" className="topic-shell" data-mobile-surface={mobileSurface}>
        <div className="workbench-head">
          <TopBar mobile={mobile} toggleInspector={toggleInspector}/>
          <GlobalIsland chatVisible={!mobile || mobileSurface==="chat"} onJump={async item=>{
            document.querySelector<HTMLDialogElement>("#settings-dialog[open]")?.close();
            await navigation.switchTopic(item.topicId);
            navigation.showWorkspaceSurface("chat");
            setMobileSurface("chat");
            setTarget({topic:item.topicId,id:item.messageId});
          }}/>
        </div>
        <main className="workspace" aria-label="终端工作区">
          {mobile && mobileSurface==="topics" && <MobileTopics onSelect={()=>setMobileSurface("chat")}/>}
          <SettingsDrawer mobile={mobile} mobileActive={mobileSurface==="settings"} openMobile={openMobileSettings}/>
          <p id="mention-notice" className="banner" role="status" hidden></p>
          <div id="connection-retry" role="status" hidden>
            <span id="connection-retry-text" />
            <button type="button" id="connection-retry-button" className="ui-button ui-button--ghost ui-button--compact">重新同步</button>
          </div>
          <p id="connection-error" className="banner" role="alert" hidden></p>
          <div id="navigation-loading" role="status" aria-atomic="true" hidden>
            <span className="navigation-mark" aria-hidden="true">
              <img src="/platform-mark.svg" width="22" height="22" alt="" />
            </span>
            <span id="navigation-target"/>
          </div>
          <div id="workspace-stage">
            <section className="topic-workspace" id="agent-stage">
              <div id="terminal-parking" hidden />
              <div id="group-workspace">
                <GroupChat target={target} clearTarget={setTarget} visible={!mobile || mobileSurface==="chat"} sentApplication={sentApplication}/>
                <div id="chat-divider" className="pane-divider" role="separator" tabIndex={0} aria-orientation="vertical"
                  aria-label="调整群聊宽度" aria-controls="group-chat workspace-layout" aria-valuemin={0} aria-valuemax={100} hidden />
                <WorkspaceLayout mobile={mobile}/>
              </div>
              <EmptyWorkspace />
            </section>
            <div id="inspector-divider" className="pane-divider" role="separator" tabIndex={0} aria-orientation="vertical"
              aria-label="调整右侧预览宽度" aria-controls="agent-stage inspector-shell" aria-valuemin={22} aria-valuemax={90} aria-valuenow={32} hidden/>
            <InspectorShell />
          </div>
        </main>
        <MobileNavigation surface={mobileSurface} select={setMobileSurface}/>
        <footer className="workbench-registration"><a href="https://beian.miit.gov.cn/" target="_blank" rel="noopener noreferrer">豫ICP备2026068282号</a></footer>
      </div>
      <AgentConfigDialog />
      <TopicDialog />
      <NewAgentDialog />

      <SetupDialog />
      <FolderDialog />
      <MentionPickerPopover />
      <ShortcutsDialog />
      <FilesDialog />
      <PreviewDialog />
      <FederationDialog />
      <GroupCollaborationDialog applicationSent={showApplication}/>
      <ConfirmDialog />
      <Toast />
    </GitWorkspace>
  );
}
