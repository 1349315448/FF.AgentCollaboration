using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using Microsoft.Data.Sqlite;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class TopicRepository(StoreSession db)
{
    private const string TopicColumns = "id,name,project,goal,status,folder,created_at,finished_at,finish_summary,leader_window_id";

    private static WorkbenchTopic ReadTopic(SqliteDataReader row) => new(row.GetString(0), row.GetString(1), row.GetString(2),
        Optional(row, 3), row.GetString(4), Optional(row, 5), row.GetString(6), Optional(row, 7), Optional(row, 8), Optional(row, 9));

    internal List<WorkbenchTopic> Topics() => db.Read($"SELECT {TopicColumns} FROM topics WHERE deleted_at IS NULL ORDER BY rowid", ReadTopic);

    internal WorkbenchTopic Topic(string id, bool includeDeleted = false) =>
        db.Read($"SELECT {TopicColumns} FROM topics WHERE id=$p0 AND (deleted_at IS NULL OR $p1)", ReadTopic, id, includeDeleted)
        .SingleOrDefault() ?? throw new WorkbenchError("找不到这个话题", WorkbenchFailure.NotFound);

    // 仅本机人工入口调用。确认时的快照已过期则需重新查看当前组长。
    internal void SetTopicLeader(string topicId, string? windowId, string? expectedLeaderWindowId = null)
    {
        var topic = Topic(topicId);
        if (topic.Status != "active")
            throw new WorkbenchError("请先重新打开这个话题", WorkbenchFailure.Conflict);
        if (expectedLeaderWindowId != null && expectedLeaderWindowId != (topic.LeaderWindowId ?? ""))
            throw new WorkbenchError("话题组长已变更，请重新确认", WorkbenchFailure.Conflict);
        if (windowId != null && new WindowRepository(db).Window(windowId).TopicId != topicId)
            throw new WorkbenchError("组长必须是当前话题的 Agent");
        db.Exec("UPDATE topics SET leader_window_id=$p1 WHERE id=$p0", topicId, windowId);
    }

    internal string? QueueHint(AgentWindow target)
    {
        var topic = Topic(target.TopicId);
        if (target.Online && topic.Status == "active") return null;
        string location = topic.Folder == null ? "当前共用交接目录：" + new StorageDirectoryRepository(db).Handoffs : "话题归档目录：" + topic.Folder;
        return "消息已排队。" + location;
    }

    internal void Insert(string id, string name, string project, string? goal) =>
        db.Exec("INSERT INTO topics(id,name,project,goal) VALUES($p0,$p1,$p2,$p3)", id, name, project, goal);

    internal void Rename(string id, string name, string? goal) =>
        db.Exec("UPDATE topics SET name=$p1,goal=$p2 WHERE id=$p0 AND deleted_at IS NULL", id, name, goal);
}
