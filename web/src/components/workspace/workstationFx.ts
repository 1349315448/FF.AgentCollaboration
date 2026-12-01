import type { ChatFlight } from "../chat/chatModel";
import { layout, selectedTopicId, snapshot, switchingTopic, type Snapshot } from "../../store/workbenchStore";
import {
  clearOfficeActors,
  enqueueAgentPeerVisit,
  enqueueSecretaryDispatch,
  enqueueSecretaryReport,
} from "./officeActors";

type Effect = "leader" | "dispatch" | "result";
type Point = {x:number;y:number};
type Layer = {
  element:HTMLDivElement;
  listeners:AbortController;
  visibility:MutationObserver;
  motions:Set<Animation>;
};

const media=matchMedia("(prefers-reduced-motion: reduce)");
const svgNamespace="http://www.w3.org/2000/svg";
const icons={
  dispatch:"M2.5 3.5 17 10 2.5 16.5 5.5 10z M5.5 10H17",
  result:"M5 2.5h7l3 3V17H5z M8 9h4m-4 3h4"
};
let currentLayer:Layer|undefined;

export function inWorkstationOverview() {
  const overview=document.getElementById("workstation-overview");
  return layout?.workspaceMode==="workstation" && !layout.workstationFocusedId &&
    !switchingTopic && !!overview?.getClientRects().length;
}

function canPlay() {
  const overview=document.getElementById("workstation-overview");
  return document.visibilityState==="visible" && !media.matches && inWorkstationOverview() &&
    overview?.dataset.panning!=="true" && !overview?.getAnimations().some(motion=>motion.id==="workbench-focus");
}

function stopLayer(layer:Layer) {
  layer.listeners.abort();
  layer.visibility.disconnect();
  for (const motion of layer.motions) motion.cancel();
  layer.element.remove();
  if (currentLayer===layer) currentLayer=undefined;
}

export function stopWorkstationEffects() {
  if (currentLayer) stopLayer(currentLayer);
}

function makeLayer():Layer {
  const element=document.createElement("div");
  element.className="workstation-fx-layer";
  element.setAttribute("aria-hidden","true");
  const listeners=new AbortController();
  const layer:Layer={element,listeners,motions:new Set(),visibility:new MutationObserver(()=>{
    if (!canPlay()) stopLayer(layer);
  })};
  const options={signal:listeners.signal};
  window.addEventListener("resize",()=>stopLayer(layer),options);
  window.addEventListener("ff:page-retired",()=>stopLayer(layer),options);
  for (const id of ["workstation-overview","group-workspace","workspace-stage"]) {
    const node=document.getElementById(id);
    if (node) layer.visibility.observe(node,{attributes:true,attributeFilter:["hidden","inert","data-mode","data-surface","data-compact"]});
  }
  document.body.append(element);
  return layer;
}

function synchronizeMotion() {
  document.documentElement.toggleAttribute("data-workstation-fx-paused",document.visibilityState!=="visible");
  if (currentLayer && !canPlay()) stopLayer(currentLayer);
  if (document.visibilityState!=="visible" || media.matches) clearOfficeActors();
}
document.addEventListener("visibilitychange",synchronizeMotion);
media.addEventListener("change",synchronizeMotion);
synchronizeMotion();

function center(box:DOMRect):Point {
  return {x:box.left+box.width/2,y:box.top+box.height/2};
}

function visibleRect(element:Element,clip?:Element|null) {
  if (!element.getClientRects().length) return;
  const box=element.getBoundingClientRect();
  const point=center(box);
  if (!box.width || !box.height || point.x<0 || point.y<0 || point.x>=innerWidth || point.y>=innerHeight) return;
  const bounds=clip?.getBoundingClientRect();
  if (bounds && (point.x<bounds.left || point.x>=bounds.right || point.y<bounds.top || point.y>=bounds.bottom)) return;
  return box;
}

function card(id:string) {
  return document.querySelector('#workstation-overview [data-workstation="'+CSS.escape(id)+'"]');
}

function cardRect(element:Element) {
  return visibleRect(element,element.closest(".workstation-canvas"));
}

function play(element:HTMLElement,frames:Keyframe[],duration:number,easing:string,arrive?:()=>void) {
  if (!canPlay()) return;
  const layer=currentLayer??(currentLayer=makeLayer());
  layer.element.append(element);
  const motion=element.animate(frames,{duration,easing,fill:"both"});
  layer.motions.add(motion);
  const clean=()=>{
    element.remove();
    if (layer.motions.delete(motion) && layer.motions.size===0) stopLayer(layer);
  };
  void motion.finished.then(()=>{
    try { if (layer===currentLayer && canPlay()) arrive?.(); }
    finally { clean(); }
  },clean);
}

function ring(target:Element|null|undefined,effect:"leader"|"dispatch") {
  const rect=target && cardRect(target);
  if (!rect) return;
  const element=document.createElement("div");
  element.className="workstation-fx-ring";
  element.dataset.effect=effect;
  Object.assign(element.style,{left:rect.left+"px",top:rect.top+"px",width:rect.width+"px",height:rect.height+"px"});
  play(element,[{transform:"scale(.98)",opacity:.8},{transform:"scale(1.11)",opacity:0}],effect==="leader"?320:300,"ease-out");
}

function flight(effect:Effect,from:Point|undefined,to:Point|undefined,
  {arrive,flag,intoDesk}:{arrive?:()=>void;flag?:Element;intoDesk?:boolean}={}) {
  if (!from || !to || !canPlay()) return;
  const element=document.createElement("span");
  element.className="workstation-fx-flight";
  element.dataset.effect=effect;
  const svg=document.createElementNS(svgNamespace,"svg");
  if (effect==="leader" && flag) {
    svg.setAttribute("viewBox","-5 -24 28 29");
    const artwork=flag.cloneNode(true) as Element;
    artwork.removeAttribute("data-leader-badge");
    svg.append(artwork);
  } else if (effect!=="leader") {
    svg.setAttribute("viewBox","0 0 20 20");
    const path=document.createElementNS(svgNamespace,"path");
    path.setAttribute("d",icons[effect]);
    svg.append(path);
  }
  element.append(svg);

  const lift=effect==="leader"?34:effect==="dispatch"?26:24;
  const deltaX=to.x-from.x,deltaY=to.y-from.y;
  // A delivery from behind the row bends toward the open, front-left side.
  const depth=(-deltaX+deltaY*.5)/Math.hypot(1,.5);
  const bend=intoDesk && depth>0 ? Math.min(90,Math.max(24,depth*.32)) : 0;
  const frames=Array.from({length:17},(_,index)=>{
    const t=index/16;
    const arc=5*bend*t*t*(1-t), tangent=5*bend*t*(2-3*t);
    const x=from.x+deltaX*t-arc;
    const y=from.y+deltaY*t-4*lift*t*(1-t)+arc*.5;
    const angle=effect==="dispatch" ? Math.atan2(deltaY-4*lift*(1-2*t)+tangent*.5,deltaX-tangent)*180/Math.PI : 0;
    return {transform:`translate(${x}px,${y}px) translate(-50%, -50%) rotate(${angle}deg)`,opacity:index===16?.22:1};
  });
  play(element,frames,effect==="leader"?480:440,"cubic-bezier(.22,1,.36,1)",arrive);
}

function leaderHandoff(from:string,to:string) {
  const before=card(from)?.querySelector("[data-cubicle-flag-anchor]");
  const after=card(to),anchor=after?.querySelector("[data-cubicle-flag-anchor]");
  const flag=after?.querySelector("[data-leader-badge]");
  const oldBox=before && cardRect(before),newBox=anchor && cardRect(anchor);
  if (!oldBox || !newBox || !flag) return;
  flight("leader",center(oldBox),center(newBox),{flag,arrive:()=>ring(anchor,"leader")});
}

function agentMeta(id: string) {
  const view = snapshot?.windows.find(w => w.agent.id === id);
  return { engineId: view?.agent.engine, label: view?.agent.name ?? id };
}

function deliverResult(source:string,leader?:string|null,text?:string) {
  if (leader && leader!==source && card(leader)) {
    const meta = agentMeta(source);
    enqueueAgentPeerVisit(source, [leader], { ...meta, text: text ?? "汇报进展" });
  } else {
    enqueueSecretaryReport(source, text);
  }
}

export function animateWorkstationSnapshot(next:Snapshot,previous:Snapshot|undefined,topicId:string|undefined) {
  if (!previous || !topicId || selectedTopicId!==topicId || !canPlay()) return;
  const topic=next.topics.find(topic=>topic.id===topicId && topic.status==="active");
  const leader=topic?.leaderWindowId, oldLeader=previous.topics.find(topic=>topic.id===topicId)?.leaderWindowId;
  if (!topic) return;
  if (leader && oldLeader && leader!==oldLeader) leaderHandoff(oldLeader,leader);
  const known=new Set(previous.windows.filter(view=>view.agent.topicId===topicId).flatMap(view=>view.inbox.map(item=>item.id)));
  const local=next.windows.filter(view=>view.agent.topicId===topicId);
  const members=new Set(local.map(view=>view.agent.id));
  const authors=new Map<string,string|undefined>();
  for (const {inbox} of local) {
    for (const item of inbox) {
      if (item.source && members.has(item.source) && !known.has(item.id) && !item.acknowledged &&
          item.replyTo && item.finalReply!==false && ["pending","writing"].includes(item.state)) {
        authors.set(item.source, item.text);
      }
    }
  }
  for (const [source, body] of authors) deliverResult(source, leader, body);
}

const sentStates=new Set(["pending","writing","sending","sent","accepted","delivered","delivery_uncertain"]);
export function animateWorkstationMessage(entry:ChatFlight) {
  if (!canPlay() || entry.topic!==selectedTopicId || entry.replyTopic) return;
  if (entry.finalResult) {
    const leader=snapshot?.topics.find(topic=>topic.id===entry.topic)?.leaderWindowId;
    deliverResult(entry.source,leader,entry.text);
    return;
  }
  if (entry.replyTo) {
    // Direct reply to user from an agent -> secretary picks up and hands to chat
    if (entry.source !== "workbench-user" && card(entry.source)) {
      enqueueSecretaryReport(entry.source, entry.text);
    }
    return;
  }
  const targets = [...new Set((entry.receipts??[])
    .filter(receipt=>!receipt.acknowledged && sentStates.has(receipt.delivery))
    .map(receipt=>receipt.target)
    .filter(target=>target!==entry.source && !!card(target)))];
  if (!targets.length) return;

  if (entry.source === "workbench-user") {
    enqueueSecretaryDispatch(targets, entry.text);
  } else if (card(entry.source)) {
    const meta = agentMeta(entry.source);
    enqueueAgentPeerVisit(entry.source, targets, { ...meta, text: entry.text });
  }
}
