using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class ChatLinkRepository(StoreSession db)
{
    private static GroupPair ReadChatPair(Microsoft.Data.Sqlite.SqliteDataReader row) =>
        new(row.GetString(0), row.GetString(1), JsonSerializer.Deserialize<string[]>(row.GetString(2))!,
            JsonSerializer.Deserialize<string[]>(row.GetString(3))!,row.GetString(4),row.GetString(5));

    private const string ChatPairFields="first,second,first_members,second_members,first_mode,second_mode";

    internal List<GroupPair> GroupPairs() =>
        db.Read($"SELECT {ChatPairFields} FROM chat_group_link", ReadChatPair);

    // 工作台用户没有发件窗口。本机跨项目使用明确点名，同项目跨组仍检查合作名单。
    internal bool GroupRoute(WorkbenchTopic from, AgentWindow? sender, AgentWindow target)
    {
        var to = new TopicRepository(db).Topic(target.TopicId);
        if (to.Status != "active") return false;
        if (from.Id == to.Id) return sender != null || !target.DedicatedReadOnly;
        if (from.Status != "active" || sender?.DedicatedReadOnly == true || target.DedicatedReadOnly) return false;
        if (sender == null && !ProjectFolders.Same(from.Project,to.Project)) return true;
        if (from.LeaderWindowId == null || to.LeaderWindowId == null) return false;
        var pair = db.Read($"""
            SELECT {ChatPairFields} FROM chat_group_link
            WHERE first=min($p0,$p1) AND second=max($p0,$p1)
            """,ReadChatPair,from.Id,to.Id).SingleOrDefault();
        if (pair == null) return false;
        bool first = pair.First == from.Id;
        bool allowed(string id,string? leader,string[] members,string mode) =>
            mode=="all" || members.Contains(id) || mode=="legacy" && leader==id;
        return (sender == null || allowed(sender.Id,from.LeaderWindowId,
                first?pair.FirstMembers:pair.SecondMembers,first?pair.FirstMode:pair.SecondMode)) &&
            allowed(target.Id,to.LeaderWindowId,first?pair.SecondMembers:pair.FirstMembers,first?pair.SecondMode:pair.FirstMode);
    }

    // 一次保存可以修改多对合作关系。任一名单无效时，整个保存回滚。
    internal void ConfigureChatLinks(string id,ChatLinkSelection[] changes)
    {
        if (changes.Length > 100 || changes.Any(change => change == null) ||
            changes.Select(change => change.Group).Distinct(StringComparer.Ordinal).Count() != changes.Length)
            throw new WorkbenchError("请选择有效且不重复的小组，每次最多保存 100 个");
        var source = new TopicRepository(db).Topic(id);
        new ProjectPreferenceRepository(db).RegisteredProject(source.Project);
        foreach (var change in changes)
        {
            var target = new TopicRepository(db).Topic(WorkbenchInput.Id(change.Group));
            if (source.Id == target.Id) throw new WorkbenchError("请选择其他小组");
            if (!change.Enabled)
            {
                db.Exec("DELETE FROM chat_group_link WHERE first=min($p0,$p1) AND second=max($p0,$p1)",source.Id,target.Id);
                continue;
            }
            var local = ChatLinkMembers(source,change.Members,change.MemberMode);
            var peer = ChatLinkMembers(target,change.PeerMembers,change.PeerMode);
            db.Exec("""
                INSERT INTO chat_group_link(first,second,first_members,second_members,first_mode,second_mode)
                VALUES(min($p0,$p1),max($p0,$p1),CASE WHEN $p0<$p1 THEN $p2 ELSE $p3 END,
                    CASE WHEN $p0<$p1 THEN $p3 ELSE $p2 END,
                    CASE WHEN $p0<$p1 THEN $p4 ELSE $p5 END,CASE WHEN $p0<$p1 THEN $p5 ELSE $p4 END)
                ON CONFLICT(first,second) DO UPDATE SET first_members=excluded.first_members,second_members=excluded.second_members,
                    first_mode=excluded.first_mode,second_mode=excluded.second_mode
                """,source.Id,target.Id,JsonSerializer.Serialize(local),JsonSerializer.Serialize(peer),change.MemberMode??"legacy",change.PeerMode??"legacy");
        }
    }

    private string[] ChatLinkMembers(WorkbenchTopic topic,string[]? members,string? mode)
    {
        if (topic.Status != "active" || topic.LeaderWindowId is not string leader)
            throw new WorkbenchError("请先为参与合作的小组设置组长",WorkbenchFailure.Conflict);
        return new GroupRosterRepository(db).SelectGroupMembers(new WindowRepository(db).Window(leader),members ?? [],mode);
    }
}
