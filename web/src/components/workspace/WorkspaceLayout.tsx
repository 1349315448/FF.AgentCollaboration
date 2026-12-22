import { lazy, Suspense } from "react";
import { useWorkbench } from "../../store/workbenchStore";
import { useCompactViewport } from "../../services/mobileViewport";
import { navigation } from "../../services/navigation";
import { localDesks, externalDesks } from "./deskMembers";
import { WorkstationStrip } from "./WorkstationStrip";
import { MobileAgentList } from "./MobileAgentList";
import { PanelLoading } from "../common/PanelLoading";

const WorkstationGrid = lazy(() => import("./WorkstationGrid").then(m => ({ default: m.WorkstationGrid })));

export function WorkspaceLayout({mobile}:{mobile:boolean}) {
  const {topic,rosters,snapshot,workstationFocusedId,selectedAgentId,openedIds,workspaceMode}=useWorkbench();
  const members=localDesks(topic ? rosters.get(topic.id)?.members??[] : [],snapshot);
  const external=topic && snapshot ? externalDesks(topic,snapshot,members) : [];
  const allMembers=[...members,...external];
  const canAdd=topic?.status==="active";
  const compact=useCompactViewport();
  const effectiveMode=compact && workspaceMode==="chat" ? "workstation" : workspaceMode;
  const overviewHidden=effectiveMode!=="workstation" || !!workstationFocusedId;
  return (
    <div id="workspace-layout" className="workspace-layout" hidden={!topic || effectiveMode==="chat"}>
      {mobile ? <MobileAgentList key={topic?.id} topic={topic} members={members} external={external} hidden={overviewHidden}/>
        : !overviewHidden ? <Suspense fallback={<PanelLoading/>}><WorkstationGrid key={topic?.id} topic={topic} members={members} external={external} hidden={false}/></Suspense> : null}
      <div id="workstation-focus" className="workstation-focus" hidden>
        <WorkstationStrip members={allMembers} focused={workstationFocusedId} topicId={topic?.id} canAdd={canAdd}/>
        <section id="primary-panes" className="primary-panes" aria-label="聚焦终端"></section>
      </div>
      <section id="collaboration" className="collaboration" aria-label="多窗口" hidden>
        <WorkstationStrip id="tiles-strip" members={allMembers} focused={selectedAgentId} openedIds={openedIds} topicId={topic?.id} canAdd={canAdd} showBack={false}/>
        <div className="collaboration-scroll">
          <section id="panes" className="panes" aria-label="协作终端"></section>
        </div>
      </section>
      <div id="tiles-empty" className="workstation-empty" hidden>
        <p>{members.length?"点击上方或工位中的 Agent 打开终端。":"本组还没有 Agent。"}</p>
        {canAdd && !members.length && <button type="button" className="ui-button ui-button--primary"
          onClick={()=>navigation.addAgent(topic.id)}>＋ 添加 Agent</button>}
        {members.length>0 && <button type="button" className="ui-button ui-button--secondary"
          onClick={()=>navigation.setWorkspaceMode("workstation")}>查看工位</button>}
      </div>
    </div>
  );
}
