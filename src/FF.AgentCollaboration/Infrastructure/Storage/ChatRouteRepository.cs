using System.Text.Json;
using System.Text;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using Microsoft.Data.Sqlite;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class ChatRouteRepository(StoreSession db)
{
    internal ChatLink[] ChatLinks(string id)
    {
        new ProjectPreferenceRepository(db).RegisteredProject(new TopicRepository(db).Topic(id).Project);
        return db.Read("""
            SELECT t.id,t.name,w.id,w.name FROM chat_group_link l
            JOIN topics t ON t.id=CASE WHEN l.first=$p0 THEN l.second ELSE l.first END
            LEFT JOIN windows w ON w.id=t.leader_window_id AND w.closed=0
            WHERE (l.first=$p0 OR l.second=$p0) AND t.status='active' ORDER BY t.name
            """,r=>new ChatLink(r.GetString(0),r.GetString(1),Optional(r,2),Optional(r,3)),id).ToArray();
    }

    internal void SetChatLink(string from,string to,bool enabled)
    {
        var source = new TopicRepository(db).Topic(from);
        var target = new TopicRepository(db).Topic(to);
        new ProjectPreferenceRepository(db).RegisteredProject(source.Project);
        if (from == to) throw new WorkbenchError("请选择其他小组");
        if (enabled && (source.Status != "active" || target.Status != "active"))
            throw new WorkbenchError("只可关联进行中的小组",WorkbenchFailure.Conflict);
        if (enabled) db.Exec("INSERT OR IGNORE INTO chat_group_link(first,second) VALUES(min($p0,$p1),max($p0,$p1))",from,to);
        else db.Exec("DELETE FROM chat_group_link WHERE first=min($p0,$p1) AND second=max($p0,$p1)",from,to);
    }

    internal bool CanContact(AgentWindow source, AgentWindow target) =>
        source.Id != target.Id && new ChatLinkRepository(db).GroupRoute(new TopicRepository(db).Topic(source.TopicId),source,target);

    internal void RequireGroupRoute(AgentWindow source, AgentWindow target)
    {
        if (!CanContact(source,target))
            throw new WorkbenchError("当前收件 Agent 不在可联系范围内", WorkbenchFailure.Forbidden);
    }

    internal AgentWindow ExternalLeader(string topicId, string? expected = null)
    {
        var topic = new TopicRepository(db).Topic(topicId);
        if (topic.Status == "active" && topic.LeaderWindowId is string leader && (expected == null || expected == leader))
            return new WindowRepository(db).Window(leader);
        throw new WorkbenchError("跨端协作需要进行中话题的当前组长",WorkbenchFailure.Forbidden);
    }

    internal void RequireExternalLeader(AgentWindow window) => ExternalLeader(window.TopicId,window.Id);

    internal AgentWindow ExternalSender(string remote, string? topicId, string? windowId = null)
    {
        var capsule = new RemoteDirectoryRepository(db).RemoteCapsules().FirstOrDefault(r => r.Id == remote && r.Status == "approved" &&
            (topicId == null || r.TopicId == topicId) &&
            (windowId == null || new TopicRepository(db).Topic(r.TopicId).LeaderWindowId == windowId))
            ?? throw new WorkbenchError("没有有效的跨端协作授权",WorkbenchFailure.Forbidden);
        var leader = ExternalLeader(capsule.TopicId,windowId);
        if (capsule.DeniedAgentIds.Contains(leader.Id) || new PeerAccessRepository(db).DedicatedReader(leader.Id))
            throw new WorkbenchError("当前组长的跨端协作权限已失效",WorkbenchFailure.Forbidden);
        return leader;
    }

    internal (string? Topic, string? Post) UserDispatchOrigin(string remote, string dispatch) => db.Read("""
        SELECT p.topic,p.id FROM chat_delivery d JOIN chat_post p ON p.id=d.post
        WHERE d.id=$p0 AND d.target=$p1 AND d.remote=1 AND p.source=$p2
        """, r => ((string?)r.GetString(0),(string?)r.GetString(1)), dispatch,remote,InboxItem.ChatUser).SingleOrDefault();

    internal void RequireUserRemote(string remote, string dispatch)
    {
        var (topic, _) = UserDispatchOrigin(remote,dispatch);
        if (topic == null || new TopicRepository(db).Topic(topic).Status != "active" ||
            !new RemoteDirectoryRepository(db).RemoteCapsules().Any(r => r.Id == remote && r.TopicId == topic && r.Status == "approved"))
            throw new FederationException(403,"peer_not_approved");
    }

    internal void UpdateTeamContext(string grant, bool changeGoal, string? goal, TeamRoleEdit[] roles)
    {
        if ((!changeGoal && roles.Length == 0) || roles.Length > 50) throw new WorkbenchError("请选择要更新的目标或组员职责");
        if (goal?.Length > 2000) throw new WorkbenchError("话题目标最多 2000 字");
        var source = new WindowRepository(db).Caller(grant);
        RequireExternalLeader(source);
        if (new PeerAccessRepository(db).DedicatedReader(source.Id)) throw new WorkbenchError("专用审阅会话无团队编辑权限",WorkbenchFailure.Forbidden);
        if (changeGoal) db.Exec("UPDATE topics SET goal=$p1 WHERE id=$p0",source.TopicId,goal?.Trim());
        foreach (var edit in roles)
        {
            var window = new WindowRepository(db).Window(WorkbenchInput.Id(edit.AgentId));
            if (window.TopicId != source.TopicId)
                throw new WorkbenchError("只能编辑本组成员职责",WorkbenchFailure.Forbidden);
            db.Exec("UPDATE windows SET role=$p1 WHERE id=$p0 AND closed=0",window.Id,WorkbenchInput.AgentRole(edit.Role));
        }
    }

    internal void RequireBroadcastLeader(AgentWindow source)
    {
        var topic = new TopicRepository(db).Topic(source.TopicId);
        if (topic.LeaderWindowId != source.Id || topic.Status != "active" || new PeerAccessRepository(db).DedicatedReader(source.Id))
            throw new WorkbenchError("只有进行中话题的组长可以 @全部", WorkbenchFailure.Forbidden);
    }
}
