import { modelLabel, modelTitle, type Snapshot, type Topic, type WindowView } from "../../store/workbenchStore";
import { engineNames } from "../../services/engines";
import { navigation, openChatRecipient, peerAgentPresence, peerPresence, remoteOnline } from "../../services/navigation";
import { openGroupCollaboration, approvedGroupRecipients } from "../../services/permanentGroups";
import { openRemoteDetails, viewReturnContact } from "../federation/Federation";
import { chatTargets, groupLinks } from "../chat/chatModel";
import { supervisionByActivity, supervisionStatus } from "./agentSupervision";
import type { DeskMember } from "./WorkstationCard";

function engineLabel(id: string) {
  const label = engineNames[id] ?? id;
  return label === "GitHub Copilot" ? "Copilot" : label;
}

export function localDesks(members: WindowView[], snapshot?: Snapshot): DeskMember[] {
  return members.map(view => ({
    ...supervisionStatus(view, snapshot),
    id: view.agent.id, name: view.agent.name, model: modelLabel(view.agent), modelTitle: modelTitle(view.agent),
    quotaModel: view.agent.sessionModel ?? view.agent.model,
    engine: engineLabel(view.agent.engine), engineId: view.agent.engine, project: view.agent.project, online: view.agent.online,
    leader: view.agent.isLeader,
    workingMs: view.workingMs ?? null, workingSince: view.workingSince ?? null,
    inboxCount: view.inbox.filter(item => !item.acknowledged && (item.state === "pending" || item.state === "delivery_uncertain")).length,
    open: () => navigation.focusWorkstation(view.agent.id)
  }));
}

export function externalDesks(topic: Topic, snapshot: Snapshot, local: DeskMember[]): DeskMember[] {
  const desks = new Map<string, DeskMember>();
  function add(member: Omit<DeskMember, "supervision" | "external">, supervision?: DeskMember["supervision"]) {
    if (!desks.has(member.id))
      desks.set(member.id, { ...member, external: true, supervision: supervision ?? (member.online ? "idle" : "offline") });
  }
  for (const remote of snapshot.federation?.remotes ?? []) {
    if (remote.topicId !== topic.id || remote.status !== "approved") continue;
    const online = remoteOnline(remote), remaining = remote.quota?.remaining;
    const { activity, label } = peerAgentPresence(online, remote.connected, remote.activity);
    add({
      id: remote.id, name: remote.agentName, engine: remote.engine ? engineLabel(remote.engine) : "远程 Agent", engineId: remote.engine,
      status: label, online, detail: remote.nodeName,
      quota: remaining == null ? undefined : String(remaining),
      open: () => void openChatRecipient(topic.id, [remote.id], () => openRemoteDetails(remote.id, topic.id))
    }, supervisionByActivity[activity]);
  }
  const localIds = new Set(local.map(member => member.id));
  for (const contact of snapshot.federation?.contacts ?? []) {
    if (!localIds.has(contact.windowId)) continue;
    const detail = () => viewReturnContact(contact.id), online = contact.online && contact.connected !== false;
    add({
      id: contact.id, name: contact.name, engine: "协作联系人", status: peerPresence(online, contact.connected),
      online, detail: contact.nodeName,
      open: () => contact.grantId && contact.canMention
        ? void openChatRecipient(topic.id, ["grant:" + contact.grantId + ":" + contact.id], detail) : detail()
    });
  }
  const recipients = approvedGroupRecipients(snapshot.federation?.groups, topic.id);
  const windows = new Map(snapshot.windows.map(view => [view.agent.id, view]));
  for (const target of chatTargets(snapshot, topic, groupLinks(snapshot, topic))) {
    if (!target.linked || target.kind !== "agent" || target.groupId !== topic.id + "/partners") continue;
    const view = windows.get(target.key);
    const state = view && supervisionStatus(view, snapshot);
    const recipient = recipients.find(item => item.key === target.key);
    const open = () => {
      if (view) navigation.selectAgent(view.agent.topicId, view.agent.id);
      else if (recipient) openGroupCollaboration(recipient.link, "external", recipient.window);
    };
    const online = view?.agent.online ?? recipient?.online ?? false;
    add({
      id: target.key, name: target.name.slice(1), engine: target.engine ?? "协作 Agent", engineId: view?.agent.engine ?? recipient?.engine,
      model: modelLabel(view?.agent), modelTitle: modelTitle(view?.agent), badge: state?.badge, statusDetail: state?.statusDetail,
      online, status: state?.status ?? target.status ?? peerPresence(online), detail: target.detail,
      open: () => void openChatRecipient(topic.id, [target.key], open)
    }, state?.supervision ?? (target.activity && supervisionByActivity[target.activity]));
  }
  return [...desks.values()];
}
