using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializeTopicCache() => Exec("""
        CREATE TABLE IF NOT EXISTS topic_scratch(
            id TEXT PRIMARY KEY, topic TEXT NOT NULL, project TEXT NOT NULL, owner TEXT NOT NULL,
            identity TEXT NOT NULL, seal TEXT
        );
        CREATE INDEX IF NOT EXISTS scratch_topic ON topic_scratch(topic,project);
        """);

    internal List<TopicCacheEntry> ScratchFiles(WorkbenchTopic group) => Read("""
        SELECT id,owner,identity,seal FROM topic_scratch WHERE topic=$p0 AND project=$p1 ORDER BY id
        """, r=>new TopicCacheEntry(r.GetString(0),r.GetString(1),r.GetString(2),Optional(r,3)), group.Id, group.Project);

    internal void RegisterScratch(WorkbenchTopic group, TopicCacheEntry entry) =>
        Exec("INSERT INTO topic_scratch(id,topic,project,owner,identity) VALUES($p0,$p1,$p2,$p3,$p4)",
            entry.Id,group.Id,group.Project,entry.Owner,entry.Identity);

    internal void ReleaseScratch(WorkbenchTopic group, TopicCacheEntry entry, string seal)
    {
        if (Exec("""
            UPDATE topic_scratch SET seal=$p0 WHERE id=$p1 AND topic=$p2 AND project=$p3
            AND owner=$p4 AND identity=$p5 AND seal IS NULL
            """,seal,entry.Id,group.Id,group.Project,entry.Owner,entry.Identity)!=1)
            throw new WorkbenchError("缓存状态已变化",WorkbenchFailure.Conflict);
    }

    // 引用可以来自别组。只提取临时文件 ID，不向页面返回引用内容。
    internal HashSet<string> ScratchReferences()
    {
        var refs=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Read("""
            WITH refs(value) AS (
                SELECT files FROM chat_post UNION ALL SELECT body FROM chat_post
                UNION ALL SELECT files FROM inbox UNION ALL SELECT text FROM inbox
                UNION ALL SELECT document_ref FROM inbox UNION ALL SELECT original FROM fed_attachment
                UNION ALL SELECT local FROM fed_attachment UNION ALL SELECT packet FROM fed_group_mail
                UNION ALL SELECT body FROM fed_mail UNION ALL SELECT request FROM user_confirmations
                UNION ALL SELECT result FROM user_confirmations UNION ALL SELECT message FROM scheduled_tasks
                UNION ALL SELECT body FROM fed_outbox UNION ALL SELECT name FROM fed_outbox
                UNION ALL SELECT name FROM fed_send_file UNION ALL SELECT name FROM fed_file
            ) SELECT value FROM refs WHERE value LIKE '%.tmp%'
            """,row=>
        {
            var text=row.GetString(0);
            for (int pos=32;pos<text.Length;pos+=4)
            {
                pos=text.IndexOf(".tmp",pos,StringComparison.OrdinalIgnoreCase);
                if (pos<0) break;
                if (Guid.TryParseExact(text.AsSpan(pos-32,32),"N",out var id)) refs.Add(id.ToString("N"));
            }
            return true;
        });
        return refs;
    }

    internal void WithScratchLock(Action action) => Atomic(action);
    internal void ForgetScratch(WorkbenchTopic group, TopicCacheEntry entry) =>
        Exec("DELETE FROM topic_scratch WHERE id=$p0 AND topic=$p1 AND project=$p2 AND seal=$p3",
            entry.Id,group.Id,group.Project,entry.Seal);

    internal List<TopicCacheEntry> ProjectScratchEntries(string project) => Read("""
        SELECT id,owner,identity,seal FROM topic_scratch WHERE project=$p0 ORDER BY id
        """, r => new TopicCacheEntry(r.GetString(0), r.GetString(1), r.GetString(2), Optional(r, 3)), project);

    internal void ForgetProjectScratch(string project, TopicCacheEntry entry) =>
        Exec("DELETE FROM topic_scratch WHERE id=$p0 AND project=$p1", entry.Id, project);

    // 提取消息、任务与附件中显式引用的 output/ 相对路径，只返回小写相对路径集合，不暴露正文。
    internal HashSet<string> OutputReferences()
    {
        var refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Read("""
            WITH refs(value) AS (
                SELECT files FROM chat_post UNION ALL SELECT body FROM chat_post
                UNION ALL SELECT files FROM inbox UNION ALL SELECT text FROM inbox
                UNION ALL SELECT document_ref FROM inbox UNION ALL SELECT message FROM scheduled_tasks
            ) SELECT value FROM refs WHERE value LIKE '%output/%' OR value LIKE '%output\%'
            """, row =>
        {
            var text = row.GetString(0);
            int idx = 0;
            while (idx < text.Length)
            {
                int found = text.IndexOf("output", idx, StringComparison.OrdinalIgnoreCase);
                if (found < 0) break;
                idx = found + 6;
                if (idx >= text.Length || text[idx] is not ('/' or '\\')) continue;
                int start = idx + 1;
                int end = start;
                while (end < text.Length && text[end] is not ('"' or '\'' or '`' or ' ' or '\r' or '\n' or '\t' or ')' or ']' or '>' or ',' or ';'))
                    end++;
                if (end > start)
                {
                    var rel = text[start..end].Replace('\\', '/').TrimEnd('/').ToLowerInvariant();
                    if (rel.Length is > 0 and <= 260) refs.Add(rel);
                }
            }
            return true;
        });
        return refs;
    }
}
