using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    internal RemoteCapsule InvitableTeamRemote(string topic, string leader, string remoteId) =>
        ReadSnapshot(() => new TeamRosterRepository(Db).InvitableTeamRemote(topic, leader, remoteId));

    internal RemoteCapsule AddExternalTeamMember(string topic, string leader, string id, string role, string task) =>
        Atomic(() => new TeamRosterRepository(Db).AddExternalTeamMember(topic, leader, id, role, task));

    internal List<ExternalTeamMember> ExternalTeamMembers(string topic, string? caller) =>
        ReadSnapshot(() => new TeamRosterRepository(Db).ExternalTeamMembers(topic, caller));

    internal void RecordTeamTask(string windowId, string task) =>
        Atomic(() => new TeamRosterRepository(Db).RecordTeamTask(windowId, task));

    internal Dictionary<string, string> TeamTasks(string topicId) =>
        ReadSnapshot(() => new TeamRosterRepository(Db).TeamTasks(topicId));

    internal void QueueTeamNotice(TeamProposal proposal, string notice) =>
        Atomic(() => new TeamRosterRepository(Db).QueueTeamNotice(proposal, notice));
}
