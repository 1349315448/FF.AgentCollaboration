using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using Microsoft.Data.Sqlite;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class TopicArchiveStateRepository(StoreSession db)
{
    internal bool ProjectArchives => db.Read("SELECT 1 FROM settings WHERE key='project_archive_layout'", row => row.GetInt32(0)).Count != 0;

    internal List<FolderEntry> ArchiveChoices()
    {
        if (ProjectArchives) return [];
        string parent = new StorageDirectoryRepository(db).ArchiveRoot;
        TopicArchive.CheckPath(parent);
        if (!Directory.Exists(parent)) return [];
        var used = db.Read("SELECT folder FROM topics WHERE folder IS NOT NULL", row => row.GetString(0)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new DirectoryInfo(parent).EnumerateDirectories("*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint })
            .Where(d => !d.Name.StartsWith('.') && !used.Contains(d.FullName)).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .Select(d => new FolderEntry(d.Name, d.FullName)).ToList();
    }

    internal void BindArchive(WorkbenchTopic topic, string? existing)
    {
        string root = new StorageDirectoryRepository(db).ArchiveRoot;
        if (ProjectArchives)
        {
            if (!string.IsNullOrWhiteSpace(existing)) throw new WorkbenchError("话题归档由项目知识库自动管理");
            string knowledge = Path.Combine(topic.Project, KnowledgeFiles.Folder);
            root = Path.Combine(knowledge, "project", "archives");
            KnowledgeFiles.EnsureDirectory(root);
            if (new KnowledgeSettingsRepository(db).KnowledgeMode(topic.Project) != "shared") KnowledgeGitRules.Configure(topic.Project, knowledge, localOnly: true);
        }
        if (!string.IsNullOrWhiteSpace(existing))
        {
            existing = ProjectFolders.Resolve(existing);
            if (db.Read("SELECT 1 FROM topics WHERE folder=$p0 COLLATE NOCASE", row => row.GetInt32(0), existing).Count != 0)
                throw new WorkbenchError("这个目录已关联其他话题", WorkbenchFailure.Conflict);
        }
        string folder = TopicArchive.Create(root, topic, existing);
        db.Exec("UPDATE topics SET folder=$p1 WHERE id=$p0", topic.Id, folder);
    }

    internal void ReleaseArchivedWindows(string topicId)
    {
        if (new TopicRepository(db).Topic(topicId,includeDeleted:true).Status!="finished")
            throw new WorkbenchError("小组尚未归档",WorkbenchFailure.Conflict);
        foreach (var window in new WindowRepository(db).Windows().Where(w=>w.TopicId==topicId))
        {
            new InboxRepository(db).ClearWake(window.Id);
            new PeerGrantRepository(db).DisableAgentSharing(window.Id);
        }
        db.Exec("""
            INSERT OR IGNORE INTO released_sessions(window_id,session)
            SELECT id,session FROM windows WHERE topic_id=$p0 AND session IS NOT NULL;
            UPDATE windows SET closed=1,online=0,idle_sleeping=0,grant_hash=NULL,auto_start=0,session=NULL WHERE topic_id=$p0;
            UPDATE topics SET leader_window_id=NULL WHERE id=$p0
            """,topicId);
    }

    internal List<ReleasedSession> ReleasedSessions() => db.Read("""
        SELECT w.id,w.name,w.engine,w.project,r.session,coalesce(w.session_title,r.session),t.name
        FROM released_sessions r JOIN windows w ON w.id=r.window_id JOIN topics t ON t.id=w.topic_id
        ORDER BY t.finished_at DESC,w.rowid DESC
        """,r=>new ReleasedSession(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetString(5),r.GetString(6)));

    internal string[] DeleteArchivedTopic(string id)
    {
        string[] windows = [];
        if (new TopicRepository(db).Topic(id).Status != "finished")
            throw new WorkbenchError("请先归档这个小组", WorkbenchFailure.Conflict);
        windows = db.Read("SELECT id FROM windows WHERE topic_id=$p0 AND closed=0", row => row.GetString(0), id).ToArray();
        foreach (string window in windows)
        {
            new InboxRepository(db).ClearWake(window);
            new PeerGrantRepository(db).DisableAgentSharing(window);
        }
        foreach (string link in db.Read("""
            SELECT l.id FROM fed_group_link l JOIN fed_grant g ON g.id=l.id
            WHERE l.topic=$p0 AND g.status IN ('pending','approved')
            """, row => row.GetString(0), id))
            new GroupLinkRepository(db).StopGroupLink(link,"revoked");
        db.Exec("""
            UPDATE windows SET closed=1,online=0,idle_sleeping=0,grant_hash=NULL WHERE topic_id=$p0 AND closed=0;
            DELETE FROM chat_group_link WHERE first=$p0 OR second=$p0;
            DELETE FROM fed_contact_binding WHERE topic=$p0;
            DELETE FROM fed_remote_topic WHERE topic=$p0;
            UPDATE topics SET deleted_at=CURRENT_TIMESTAMP,leader_window_id=NULL WHERE id=$p0;
            """, id);
        return windows;
    }

    internal WorkbenchTopic SetFinishedCore(string id, bool finished, string? summary)
    {
        db.Exec("""
            UPDATE topics SET status=$p1,finished_at=CASE WHEN $p1='finished' THEN coalesce(finished_at,CURRENT_TIMESTAMP) END,
                finish_summary=CASE WHEN $p1='finished' THEN coalesce(finish_summary,$p2) END WHERE id=$p0
            """, id, finished ? "finished" : "active", summary);
        var topic = new TopicRepository(db).Topic(id);
        if (finished)
        {
            new ScheduleRepository(db).StopTopicSchedules(id);
            WriteCollaborationLog(topic);
        }
        return topic;
    }

    internal void WriteCollaborationLog(WorkbenchTopic topic)
    {
        string folder = topic.Folder!;
        static string Cell(string value) => value.ReplaceLineEndings(" ").Replace("|", "\\|");
        var lines = new System.Text.StringBuilder().Append("# ").Append(topic.Name).AppendLine(" · 协作记录").AppendLine();
        if (topic.FinishSummary != null) lines.AppendLine(topic.FinishSummary).AppendLine();
        lines.AppendLine("| 时间（UTC） | 发件人 → 收件人 | 摘要 | 状态 | 文档路径 |")
            .AppendLine("|---|---|---|---|---|");
        string legacy = new StorageDirectoryRepository(db).Handoffs;
        var rows = db.Read("""
            SELECT i.created_at,CASE WHEN s.topic_id<>$p0 THEN coalesce(st.name||'/','') ELSE '' END || i.sender,
                   CASE WHEN i.topic_id<>$p0 THEN coalesce(tt.name||'/','') ELSE '' END || coalesce(t.name,i.target),
                   substr(i.text,1,220),i.state,i.document,i.document_ref,i.id
            FROM inbox i LEFT JOIN windows s ON s.id=i.source LEFT JOIN topics st ON st.id=s.topic_id
            LEFT JOIN windows t ON t.id=i.target LEFT JOIN topics tt ON tt.id=i.topic_id
            WHERE i.topic_id=$p0 OR i.source IN (SELECT id FROM windows WHERE topic_id=$p0) ORDER BY i.created_at,i.rowid
            """, row =>
            {
                string? reference = Optional(row, 6);
                string? document = row.GetBoolean(5) ? StorageDirectoryRepository.DocumentPath(legacy, reference ?? row.GetString(7)) : reference;
                string path = document == null ? "—" : Path.GetRelativePath(folder, document).Replace('\\', '/');
                return $"| {Optional(row, 0) ?? "历史时间未记录"} | {Cell(row.GetString(1))} → {Cell(row.GetString(2))} | {Cell(row.GetString(3))} | {row.GetString(4)} | {Cell(path)} |";
            }, topic.Id);
        foreach (var row in rows) lines.AppendLine(row);
        foreach (var row in db.Read("""
            SELECT p.created_at,p.sender,substr(p.body,1,220)
            FROM chat_post p WHERE p.topic=$p0 AND NOT EXISTS(
                SELECT 1 FROM chat_delivery d JOIN inbox i ON i.id=d.id WHERE d.post=p.id)
            ORDER BY p.created_at,p.rowid
            """, row => $"| {row.GetString(0)} | {Cell(row.GetString(1))} | {Cell(row.GetString(2))} | 群聊 | — |", topic.Id))
            lines.AppendLine(row);
        TopicArchive.Publish(Path.Combine(folder, "collab-log.md"), lines.ToString(), overwrite: true);
    }
}
