import type { DeskMember } from "./WorkstationCard";

export function deskMemberGroups(members:DeskMember[]) {
  const leader=members.find(member=>member.leader && !member.external);
  const online=members.filter(member=>member!==leader && member.online);
  const offline=members.filter(member=>member!==leader && !member.online);
  return {first:leader ? [leader,...online] : online,offline,leader};
}
