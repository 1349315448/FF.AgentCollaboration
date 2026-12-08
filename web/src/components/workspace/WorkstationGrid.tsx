import { useCallback, useEffect, useLayoutEffect, useRef, useState, type CSSProperties, type PointerEvent } from "react";
import { modelLabel, modelTitle, type Snapshot, type Topic, type WindowView } from "../../store/workbenchStore";
import { engineNames } from "../../services/engines";
import { navigation, openChatRecipient, peerAgentPresence, peerPresence, remoteOnline } from "../../services/navigation";
import { openGroupCollaboration, approvedGroupRecipients } from "../../services/permanentGroups";
import { openRemoteDetails, viewReturnContact } from "../federation/Federation";
import { chatTargets, groupLinks } from "../chat/chatModel";
import { WorkspaceIcon } from "../layout/WorkspaceIcon";
import { supervisionByActivity, supervisionStatus } from "./agentSupervision";
import { WorkstationCard, type DeskMember } from "./WorkstationCard";
import { stopWorkstationEffects } from "./workstationFx";
import { OfficeProp, ReceptionDesk } from "./OfficeAvatar";
import { setOfficeStylePreference, useOfficeStyle, type OfficeStyle } from "../../services/officeStyle";
import officeWallImg from "../../assets/sprites/office-scene-wall.png";
import officeFloorImg from "../../assets/sprites/office-scene-floor.png";

const officeSceneVars = {
  "--office-wall-img": `url("${officeWallImg}")`,
  "--office-floor-img": `url("${officeFloorImg}")`,
} as CSSProperties;

function engineLabel(id:string) {
  const label=engineNames[id]??id;
  return label==="GitHub Copilot" ? "Copilot" : label;
}

export function localDesks(members:WindowView[],snapshot?:Snapshot):DeskMember[] {
  return members.map(view=>({
    ...supervisionStatus(view,snapshot),
    id:view.agent.id, name:view.agent.name, model:modelLabel(view.agent), modelTitle:modelTitle(view.agent),
    quotaModel:view.agent.sessionModel??view.agent.model,
    engine:engineLabel(view.agent.engine), engineId:view.agent.engine, project:view.agent.project, online:view.agent.online,
    leader:view.agent.isLeader,
    workingMs:view.workingMs ?? null, workingSince:view.workingSince ?? null,
    inboxCount:view.inbox.filter(item=>!item.acknowledged && (item.state==="pending" || item.state==="delivery_uncertain")).length,
    open:()=>navigation.focusWorkstation(view.agent.id)
  }));
}

export function externalDesks(topic:Topic,snapshot:Snapshot,local:DeskMember[]):DeskMember[] {
  const desks=new Map<string,DeskMember>();
  function add(member:Omit<DeskMember,"supervision"|"external">, supervision?:DeskMember["supervision"]) {
    if (!desks.has(member.id))
      desks.set(member.id,{...member,external:true,supervision:supervision??(member.online?"idle":"offline")});
  }
  for (const remote of snapshot.federation?.remotes??[]) {
    if (remote.topicId!==topic.id || remote.status!=="approved") continue;
    const online=remoteOnline(remote), remaining=remote.quota?.remaining;
    const {activity,label}=peerAgentPresence(online,remote.connected,remote.activity);
    add({id:remote.id,name:remote.agentName,engine:remote.engine?engineLabel(remote.engine):"远程 Agent",engineId:remote.engine,
      status:label,online,detail:remote.nodeName,
      quota:remaining==null?undefined:String(remaining),
      open:()=>void openChatRecipient(topic.id,[remote.id],()=>openRemoteDetails(remote.id,topic.id))},supervisionByActivity[activity]);
  }
  const localIds=new Set(local.map(member=>member.id));
  for (const contact of snapshot.federation?.contacts??[]) {
    if (!localIds.has(contact.windowId)) continue;
    const detail=()=>viewReturnContact(contact.id),online=contact.online && contact.connected!==false;
    add({id:contact.id,name:contact.name,engine:"协作联系人",status:peerPresence(online,contact.connected),
      online,detail:contact.nodeName,
      open:()=>contact.grantId && contact.canMention
        ? void openChatRecipient(topic.id,["grant:"+contact.grantId+":"+contact.id],detail) : detail()});
  }
  const recipients=approvedGroupRecipients(snapshot.federation?.groups,topic.id);
  const windows=new Map(snapshot.windows.map(view=>[view.agent.id,view]));
  for (const target of chatTargets(snapshot,topic,groupLinks(snapshot,topic))) {
    if (!target.linked || target.kind!=="agent" || target.groupId!==topic.id+"/partners") continue;
    const view=windows.get(target.key);
    const state=view && supervisionStatus(view,snapshot);
    const recipient=recipients.find(item=>item.key===target.key);
    const open=()=>{
      if (view) navigation.selectAgent(view.agent.topicId,view.agent.id);
      else if (recipient) openGroupCollaboration(recipient.link,"external",recipient.window);
    };
    const online=view?.agent.online??recipient?.online??false;
    add({id:target.key,name:target.name.slice(1),engine:target.engine??"协作 Agent",engineId:view?.agent.engine??recipient?.engine,
      model:modelLabel(view?.agent),modelTitle:modelTitle(view?.agent),badge:state?.badge,statusDetail:state?.statusDetail,
      online,status:state?.status??target.status??peerPresence(online),detail:target.detail,
      open:()=>void openChatRecipient(topic.id,[target.key],open)},state?.supervision??(target.activity && supervisionByActivity[target.activity]));
  }
  return [...desks.values()];
}

type Camera = { x: number; y: number; scale: number };
const initialCamera: Camera = { x: 0, y: 0, scale: 1 };
const canvasInset = 24;
const dragHandleInset = 48;
const minimumZoom = .55;
const maximumZoom = 2.2;

export function WorkstationGrid({topic,members,external,hidden}:{topic?:Topic;members:DeskMember[];external:DeskMember[];hidden:boolean}) {
  const viewportRef = useRef<HTMLDivElement>(null);
  const roomRef = useRef<HTMLDivElement>(null);
  const [geometry, setGeometry] = useState({ width: 0, height: 0, roomWidth: 0, roomHeight: 0 });
  const [manual, setManual] = useState<Camera | null>(null);
  const [panning, setPanning] = useState(false);
  const drag = useRef<{ id: number; clientX: number; clientY: number; camera: Camera } | null>(null);
  const officeStyle = useOfficeStyle();
  const isMinimal = officeStyle === "minimal";

  useEffect(() => {
    setManual(null);
  }, [isMinimal]);

  function focusChatComposer() {
    const input = document.querySelector<HTMLElement>("#group-chat textarea, #group-chat [contenteditable]");
    input?.focus();
  }

  useLayoutEffect(() => {
    const viewport = viewportRef.current!, room = roomRef.current!;
    function measure() {
      if (!viewport.clientWidth || !viewport.clientHeight) return;
      setGeometry({ width: viewport.clientWidth, height: viewport.clientHeight,
        roomWidth: room.offsetWidth, roomHeight: room.offsetHeight });
    }
    measure();
    const observer = new ResizeObserver(measure);
    observer.observe(viewport);
    observer.observe(room);
    return () => observer.disconnect();
  }, []);

  const { width, height, roomWidth, roomHeight } = geometry;
  const fit = roomWidth && roomHeight ? Math.min(1,
    Math.max(1, width - 2 * canvasInset) / roomWidth, Math.max(1, height - 2 * canvasInset) / roomHeight) : 1;
  const clampCamera = useCallback(({ x, y, scale }: Camera) => {
    const maxX = Math.max(0, (width + roomWidth * scale) / 2 - dragHandleInset);
    const maxY = Math.max(0, (height + roomHeight * scale) / 2 - dragHandleInset);
    return { x: Math.max(-maxX, Math.min(maxX, x)), y: Math.max(-maxY, Math.min(maxY, y)), scale };
  }, [width, height, roomWidth, roomHeight]);
  const fitted = { ...initialCamera, scale: fit };
  const { x, y, scale } = manual ? clampCamera(manual) : fitted;
  const min = Math.min(fit, minimumZoom);
  // Stabilize label size while the room zooms, without crowding a densely fitted floor plan.
  const bubbleScale = Math.min(1.45, Math.max(.87, Math.min(1.12, scale)) / scale);

  const zoomAt = useCallback((factor: number, px = 0, py = 0) => {
    stopWorkstationEffects();
    setManual(previous => {
      const current = previous ? clampCamera(previous) : { ...initialCamera, scale: fit };
      const scale = Math.max(min, Math.min(maximumZoom, current.scale * factor));
      if (scale === current.scale) return previous;
      const ratio = scale / current.scale;
      return clampCamera({ x: px + (current.x - px) * ratio, y: py + (current.y - py) * ratio, scale });
    });
  }, [clampCamera, fit, min]);

  useEffect(() => {
    const viewport = viewportRef.current!;
    function wheel(event: WheelEvent) {
      if (!event.deltaY) return;
      event.preventDefault();
      if (drag.current) return;
      const bounds = viewport.getBoundingClientRect();
      const delta = event.deltaY * (event.deltaMode === 1 ? 16 : event.deltaMode === 2 ? bounds.height : 1);
      zoomAt(Math.exp(-delta * .0018), event.clientX - bounds.left - bounds.width / 2,
        event.clientY - bounds.top - bounds.height / 2);
    }
    viewport.addEventListener("wheel", wheel, { passive: false });
    return () => viewport.removeEventListener("wheel", wheel);
  }, [zoomAt]);

  useLayoutEffect(() => { stopWorkstationEffects(); }, [x, y, scale, roomWidth, roomHeight, width, height]);

  function startPan(event: PointerEvent<HTMLDivElement>) {
    if (event.button !== 0 || !event.isPrimary || (event.target as Element).closest("button,a,input,select,textarea,[popover]")) return;
    event.currentTarget.setPointerCapture(event.pointerId);
    drag.current = { id: event.pointerId, clientX: event.clientX, clientY: event.clientY, camera: { x, y, scale } };
    stopWorkstationEffects();
    setPanning(true);
  }
  function movePan(event: PointerEvent<HTMLDivElement>) {
    const start = drag.current;
    if (start?.id !== event.pointerId) return;
    setManual(clampCamera({ x: start.camera.x + event.clientX - start.clientX,
      y: start.camera.y + event.clientY - start.clientY, scale: start.camera.scale }));
  }
  function endPan(event: PointerEvent<HTMLDivElement>) {
    if (drag.current?.id !== event.pointerId) return;
    drag.current = null;
    setPanning(false);
  }

  return <section id="workstation-overview" className="workstation-stage" aria-label="工位总览" hidden={hidden}
    data-office-style={officeStyle}
    data-panning={panning || undefined} data-details={scale >= 1.2 || undefined}
    style={{
      ...officeSceneVars,
      "--desk-bubble-scale": bubbleScale,
      "--canvas-pan-x": `${x}px`,
      "--canvas-pan-y": `${y}px`,
      "--canvas-scale": scale,
    } as CSSProperties}>
    <div className="workstation-canvas" ref={viewportRef}
      onPointerDown={startPan} onPointerMove={movePan} onLostPointerCapture={endPan}
      onFocusCapture={event => {
        if (!(event.target as Element).matches(":focus-visible")) return;
        const pane = event.currentTarget.getBoundingClientRect(), target = event.target.getBoundingClientRect();
        const centerX = (target.left + target.right) / 2, centerY = (target.top + target.bottom) / 2;
        if (centerX < pane.left || centerX > pane.right || centerY < pane.top || centerY > pane.bottom) {
          setManual(clampCamera({ x: x + pane.left + pane.width / 2 - centerX, y: y + pane.top + pane.height / 2 - centerY, scale }));
        }
      }}>
      <div className="office-room" ref={roomRef}
        style={{ transform: `translate(${x}px, ${y}px) scale(${scale}) translate(-50%, -50%)` }}>
        {!isMinimal && <div className="office-scene-backdrop" aria-hidden="true">
          <div className="office-scene-ceiling" />
          <div className="office-scene-wall" />
          <div className="office-scene-floor" />
        </div>}
        {members.length===0 ? <div className="workstation-empty office-empty">
          <WorkspaceIcon name="terminal"/>
          <p>本组还没有 Agent。</p>
          {topic?.status==="active" && <button type="button" className="ui-button ui-button--primary"
            onClick={()=>navigation.addAgent(topic.id)}>＋ 添加 Agent</button>}
        </div> : isMinimal ? <div className="office-floor-plan office-floor-plan--minimal">
          <OfficeBanks members={members} styleMode="minimal" />
        </div> : <div className="office-floor-plan">
          <div className="office-reception-zone">
            <OfficeProp kind="cabinet" className="office-prop--reception-cabinet" />
            <OfficeProp kind="plant" className="office-prop--reception-plant" />
            <ReceptionDesk away={false} onClick={focusChatComposer} />
            <OfficeProp kind="lounge" className="office-prop--lounge" />
          </div>
          <div className="office-main-zone">
            <div className="office-zone-rug" aria-hidden="true" />
            <OfficeProp kind="cabinet" className="office-prop--cabinet" />
            <OfficeProp kind="plant" className="office-prop--wall-plant" />
            <OfficeProp kind="coffee" className="office-prop--coffee" />
            <OfficeProp kind="plant" className="office-prop--corner-plant" />
            <OfficeBanks members={members} styleMode="chibi" />
          </div>
        </div>}
        {external.length>0 && <section className="workstation-external" aria-label="外部协作者">
          <h2>访客工位区 · 外部协作者</h2>
          <OfficeBanks members={external} visitor styleMode={officeStyle}/>
        </section>}
      </div>
    </div>
    <div className="workstation-zoom" role="group" aria-label="工位画布控制">
      <div className="workstation-style-toggle" role="group" aria-label="工作区风格">
        <button type="button" className="ui-button ui-button--ghost" aria-pressed={officeStyle === "minimal"}
          onClick={() => setOfficeStylePreference("minimal")}>简约</button>
        <button type="button" className="ui-button ui-button--ghost" aria-pressed={officeStyle === "chibi"}
          onClick={() => setOfficeStylePreference("chibi")}>Q版</button>
      </div>
      <span className="workstation-zoom-sep" aria-hidden="true"/>
      {topic?.status === "active" && members.length > 0 && <>
        <button type="button" className="ui-button ui-button--ghost workstation-zoom-add"
          onClick={() => navigation.addAgent(topic.id)}>＋ 添加 Agent</button>
        <span className="workstation-zoom-sep" aria-hidden="true"/>
      </>}
      <button type="button" className="ui-button ui-button--ghost" aria-label="缩小工位画布" disabled={scale <= min} onClick={() => zoomAt(.8)}>−</button>
      <output aria-label="工位画布缩放比例">{Math.round(scale * 100)}%</output>
      <button type="button" className="ui-button ui-button--ghost" aria-label="放大工位画布" disabled={scale >= maximumZoom} onClick={() => zoomAt(1.25)}>＋</button>
      <button type="button" className="ui-button ui-button--ghost" onClick={() => setManual(null)}>适应画面</button>
    </div>
  </section>;
}

const desksPerBank = 3;
const BANK_METRICS: Record<OfficeStyle, { w: number; h: number; sx: number; sy: number; rx: number; ry: number }> = {
  chibi: { w: 332, h: 238, sx: 256, sy: 128, rx: 332, ry: 166 },
  minimal: { w: 264, h: 156, sx: 196, sy: 98, rx: 244, ry: 122 },
};

function OfficeBanks({ members, visitor = false, awayIds, styleMode = "chibi" }: {
  members: DeskMember[];
  visitor?: boolean;
  awayIds?: ReadonlySet<string>;
  styleMode?: OfficeStyle;
}) {
  const m = BANK_METRICS[styleMode];
  const banks = Array.from({ length: Math.ceil(members.length / desksPerBank) }, (_, index) =>
    members.slice(index * desksPerBank, (index + 1) * desksPerBank)
  );
  const bankCount = banks.length;
  const clusterWidth = (bankCount - 1) * m.rx + (banks[0].length - 1) * m.sx + m.w;
  const clusterHeight = Math.max(...banks.map((group, index) => index * m.ry + (group.length - 1) * m.sy + m.h));

  return <div className="office-banks" data-visitor={visitor || undefined}
    style={{ width: `${clusterWidth}px`, height: `${clusterHeight}px` }}>
    {banks.map((group, index) => {
      const bankW = (group.length - 1) * m.sx + m.w;
      const bankH = (group.length - 1) * m.sy + m.h;
      const bankLeft = (bankCount - 1 - index) * m.rx;
      const bankTop = index * m.ry;
      return <div className="office-bank" key={index}
        style={{ left: `${bankLeft}px`, top: `${bankTop}px`, width: `${bankW}px`, height: `${bankH}px`, zIndex: index + 1 }}>
        {group.map((member, slot) =>
          <WorkstationCard key={member.id} member={member} x={slot * m.sx} y={slot * m.sy}
            away={awayIds?.has(member.id)} styleMode={styleMode} />)}
      </div>;
    })}
  </div>;
}
