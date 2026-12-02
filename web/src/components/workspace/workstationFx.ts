import type { ChatFlight } from "../chat/chatModel";
import { layout, selectedTopicId, snapshot, switchingTopic, type Snapshot } from "../../store/workbenchStore";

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
  {arrive,flag}:{arrive?:()=>void;flag?:Element}={}) {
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
    svg.setAttribute("viewBox","0 0 24 18");
    const rect=document.createElementNS(svgNamespace,"rect");
    rect.setAttribute("x","1");
    rect.setAttribute("y","1");
    rect.setAttribute("width","22");
    rect.setAttribute("height","16");
    rect.setAttribute("rx","3");
    const flap=document.createElementNS(svgNamespace,"path");
    flap.setAttribute("d","m2 3 10 7L22 3");
    svg.append(rect,flap);
  }
  element.append(svg);

  const deltaX=to.x-from.x,deltaY=to.y-from.y;
  const dist=Math.hypot(deltaX,deltaY);
  const lift=effect==="leader" ? 42 : Math.max(58, Math.min(148, dist * 0.3));
  const duration=effect==="leader" ? 680 : Math.max(1050, Math.min(1850, Math.round(720 + dist * 0.85)));
  const turns=Math.max(1, Math.min(5, Math.round(dist / 300)));
  const degrees=(deltaX >= 0 ? 1 : -1) * turns * 360;
  const steps=24;
  const frames=Array.from({length:steps+1},(_,index)=>{
    const t=index/steps;
    const x=from.x+deltaX*t;
    const y=from.y+deltaY*t-4*lift*t*(1-t);
    const angle=effect==="leader" ? 0 : Math.min(1, t / 0.92) * degrees;
    const opacity=t < 0.06 ? t / 0.06 : Math.min(1, (1 - t) / 0.08);
    return {
      transform:`translate(${x}px,${y}px) translate(-50%, -50%) rotate(${angle.toFixed(1)}deg)`,
      opacity,
    };
  });
  play(element,frames,duration,"ease-in-out",arrive);
}

function leaderHandoff(from:string,to:string) {
  const before=card(from)?.querySelector("[data-cubicle-flag-anchor]");
  const after=card(to),anchor=after?.querySelector("[data-cubicle-flag-anchor]");
  const flag=after?.querySelector("[data-leader-badge]");
  const oldBox=before && cardRect(before),newBox=anchor && cardRect(anchor);
  if (!oldBox || !newBox || !flag) return;
  flight("leader",center(oldBox),center(newBox),{flag,arrive:()=>ring(anchor,"leader")});
}

function chatOrigin(): Point | undefined {
  const chat = document.getElementById("group-chat");
  const rect = chat && visibleRect(chat);
  return rect ? { x: rect.right - 12, y: rect.top + Math.min(rect.height * 0.52, 260) } : undefined;
}

function secretaryPoint(): { point: Point; target?: Element } | undefined {
  const reception = document.querySelector("#workstation-overview [data-reception-desk]");
  const rect = reception && cardRect(reception);
  if (rect) {
    return {
      point: { x: rect.left + rect.width * 0.54, y: rect.top + rect.height * 0.46 },
      target: reception,
    };
  }
  const fallback = chatOrigin();
  return fallback ? { point: fallback } : undefined;
}

function computerPoint(id: string): { point: Point; target: Element } | undefined {
  const el = card(id);
  if (!el) return undefined;
  const monitor = el.querySelector(".cubicle-screen-layer, .desk-screen") ?? el.querySelector(".cubicle-scene") ?? el;
  const rect = cardRect(monitor) ?? cardRect(el);
  return rect ? { point: center(rect), target: monitor } : undefined;
}

function deliverResult(source:string,leader?:string|null) {
  const from = computerPoint(source);
  if (!from) return;
  if (leader && leader !== source) {
    const to = computerPoint(leader);
    if (to) {
      flight("result", from.point, to.point, { arrive: () => ring(to.target, "dispatch") });
      return;
    }
  }
  const to = secretaryPoint();
  if (to) flight("result", from.point, to.point, { arrive: to.target ? () => ring(to.target, "dispatch") : undefined });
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
  const authors=new Set<string>();
  for (const {inbox} of local) {
    for (const item of inbox) {
      if (item.source && members.has(item.source) && !known.has(item.id) && !item.acknowledged &&
          item.replyTo && item.finalReply!==false && ["pending","writing"].includes(item.state)) {
        authors.add(item.source);
      }
    }
  }
  for (const source of authors) deliverResult(source, leader);
}

const sentStates=new Set(["pending","writing","sending","sent","accepted","delivered","delivery_uncertain"]);
export function animateWorkstationMessage(entry:ChatFlight) {
  if (!canPlay() || entry.topic!==selectedTopicId || entry.replyTopic) return;
  const receipts = entry.receipts ?? [];
  const toUser = receipts.some(r => r.target === "workbench-user");
  const targets = [...new Set(receipts
    .filter(receipt=>!receipt.acknowledged && sentStates.has(receipt.delivery))
    .map(receipt=>receipt.target)
    .filter(target=>target!==entry.source && !!card(target)))];

  if (entry.source !== "workbench-user" && (toUser || (entry.replyTo && !targets.length))) {
    const from = computerPoint(entry.source);
    const to = secretaryPoint();
    if (from && to) flight("result", from.point, to.point, { arrive: to.target ? () => ring(to.target, "dispatch") : undefined });
    if (!targets.length) return;
  }
  if (entry.finalResult) {
    const leader=snapshot?.topics.find(topic=>topic.id===entry.topic)?.leaderWindowId;
    deliverResult(entry.source,leader);
    return;
  }
  if (!targets.length) return;

  const from = entry.source === "workbench-user" ? secretaryPoint()?.point : computerPoint(entry.source)?.point;
  if (!from) return;
  const effect: Effect = entry.replyTo && entry.source !== "workbench-user" ? "result" : "dispatch";
  for (const target of targets) {
    const to = computerPoint(target);
    if (to) flight(effect, from, to.point, { arrive: () => ring(to.target, "dispatch") });
  }
}
