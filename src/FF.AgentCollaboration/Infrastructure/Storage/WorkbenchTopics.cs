using Microsoft.Data.Sqlite;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    // [T07] 复用启动事务；仅为旧数据创建默认话题，空库留给用户创建第一个话题。
    private void InitializeTopics()
    {
        Exec("""
            CREATE TABLE IF NOT EXISTS topics(
                id TEXT PRIMARY KEY, name TEXT NOT NULL COLLATE NOCASE UNIQUE, project TEXT NOT NULL, goal TEXT,
                status TEXT NOT NULL DEFAULT 'active' CHECK(status IN ('active','finished')), folder TEXT,
                created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, finished_at TEXT
            )
            """);
        if (!Read("PRAGMA table_info(topics)", row => row.GetString(1)).Contains("finish_summary"))
            Exec("ALTER TABLE topics ADD COLUMN finish_summary TEXT");
        if (!Read("PRAGMA table_info(topics)", row => row.GetString(1)).Contains("leader_window_id"))
            Exec("ALTER TABLE topics ADD COLUMN leader_window_id TEXT");
        if (!Read("PRAGMA table_info(topics)", row => row.GetString(1)).Contains("deleted_at"))
            Exec("ALTER TABLE topics ADD COLUMN deleted_at TEXT");
        if (!Read("PRAGMA table_info(windows)", row => row.GetString(1)).Contains("topic_id"))
        {
            Exec("ALTER TABLE windows ADD COLUMN topic_id TEXT NOT NULL DEFAULT ''");
            if (Read("SELECT 1 FROM windows LIMIT 1", row => row.GetInt32(0)).Count > 0)
            {
                string id = Guid.NewGuid().ToString("N");
                var legacyProject = ProjectSetting() ?? Read("SELECT project FROM windows ORDER BY rowid LIMIT 1", row => row.GetString(0)).Single();
                Exec("INSERT INTO topics(id,name,project) VALUES($p0,'默认话题',$p1)", id, legacyProject);
                Exec("UPDATE windows SET topic_id=$p0", id);
            }
        }
        if (!Read("PRAGMA table_info(inbox)", row => row.GetString(1)).Contains("topic_id"))
        {
            Exec("ALTER TABLE inbox ADD COLUMN topic_id TEXT NOT NULL DEFAULT ''");
            Exec("UPDATE inbox SET topic_id=w.topic_id FROM windows w WHERE inbox.target=w.id");
        }
        Exec("""
            CREATE UNIQUE INDEX IF NOT EXISTS topic_archive_folder ON topics(folder COLLATE NOCASE) WHERE folder IS NOT NULL;
            DROP INDEX IF EXISTS terminal_open_name;
            CREATE UNIQUE INDEX IF NOT EXISTS terminal_open_topic_name ON windows(topic_id,name) WHERE closed=0
            """);
    }

    internal List<WorkbenchTopic> Topics() =>
        ReadSnapshot(() => new TopicRepository(Db).Topics());

    internal WorkbenchTopic Topic(string id, bool includeDeleted = false) =>
        ReadSnapshot(() => new TopicRepository(Db).Topic(id, includeDeleted));

    internal void SetTopicLeader(string topicId, string? windowId, string? expectedLeaderWindowId = null) =>
        Atomic(() => new TopicRepository(Db).SetTopicLeader(topicId, windowId, expectedLeaderWindowId));

    internal WorkbenchTopic SaveTopic(string? id, TopicInput input)
    {
        string name = WorkbenchInput.Text(input.Name, "话题名", 80);
        if (name.Any(char.IsControl) || name.Contains('/') || name.Contains('@'))
            throw new WorkbenchError("话题名不能包含 /、@ 或控制字符");
        string? goal = input.Goal?.Trim();
        try
        {
            if (id == null)
            {
                id = Guid.NewGuid().ToString("N");
                string project = ProjectFolders.Resolve(input.Project ?? ProjectList().Current);
                Atomic(() =>
                {
                    new TopicRepository(Db).Insert(id, name, project, goal);
                    BindArchive(Topic(id), input.Folder);
                });
            }
            else Atomic(() => new TopicRepository(Db).Rename(id, name, goal));
        }
        catch (SqliteException error) when (error.SqliteExtendedErrorCode == 2067)
        {
            throw new WorkbenchError("这个话题名已经使用", WorkbenchFailure.Conflict);
        }
        return Topic(id);
    }

    internal bool ProjectArchives =>
        ReadSnapshot(() => new TopicArchiveStateRepository(Db).ProjectArchives);

    internal List<FolderEntry> ArchiveChoices() =>
        ReadSnapshot(() => new TopicArchiveStateRepository(Db).ArchiveChoices());

    private void BindArchive(WorkbenchTopic topic, string? existing) =>
        Atomic(() => new TopicArchiveStateRepository(Db).BindArchive(topic, existing));

    internal WorkbenchTopic SetFinished(string id,bool finished,string? summary=null)
    {
        WorkbenchTopic topic=null!;
        Atomic(() =>
        {
            if (!finished && Topic(id).Status=="finished" && Windows().Any(w=>w.TopicId==id))
                throw new WorkbenchError("请先完成 Agent 释放",WorkbenchFailure.Conflict);
            topic=SetFinishedCore(id,finished,summary);
        });
        return topic;
    }

    internal void ReleaseArchivedWindows(string topicId) =>
        Atomic(() => new TopicArchiveStateRepository(Db).ReleaseArchivedWindows(topicId));

    internal List<ReleasedSession> ReleasedSessions() =>
        ReadSnapshot(() => new TopicArchiveStateRepository(Db).ReleasedSessions());

    internal string[] DeleteArchivedTopic(string id) =>
        Atomic(() => new TopicArchiveStateRepository(Db).DeleteArchivedTopic(id));

    private WorkbenchTopic SetFinishedCore(string id, bool finished, string? summary) =>
        Atomic(() => new TopicArchiveStateRepository(Db).SetFinishedCore(id, finished, summary));

    private void WriteCollaborationLog(WorkbenchTopic topic) =>
        ReadSnapshot(() => new TopicArchiveStateRepository(Db).WriteCollaborationLog(topic));
}
