using FF.AgentCollaboration.Domain;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class ScratchRepository(StoreSession db)
{
    internal List<TopicCacheEntry> ScratchFiles(WorkbenchTopic group) => db.Read("""
        SELECT id,owner,identity,seal FROM topic_scratch WHERE topic=$p0 AND project=$p1 ORDER BY id
        """, r=>new TopicCacheEntry(r.GetString(0),r.GetString(1),r.GetString(2),Optional(r,3)), group.Id, group.Project);

    internal void RegisterScratch(WorkbenchTopic group, TopicCacheEntry entry) =>
        db.Exec("INSERT INTO topic_scratch(id,topic,project,owner,identity) VALUES($p0,$p1,$p2,$p3,$p4)",
            entry.Id,group.Id,group.Project,entry.Owner,entry.Identity);

    internal void ReleaseScratch(WorkbenchTopic group, TopicCacheEntry entry, string seal)
    {
        if (db.Exec("""
            UPDATE topic_scratch SET seal=$p0 WHERE id=$p1 AND topic=$p2 AND project=$p3
            AND owner=$p4 AND identity=$p5 AND seal IS NULL
            """,seal,entry.Id,group.Id,group.Project,entry.Owner,entry.Identity)!=1)
            throw new WorkbenchError("缓存状态已变化",WorkbenchFailure.Conflict);
    }

    // 引用可以来自别组。只提取临时文件 ID，不向页面返回引用内容。
    internal HashSet<string> ScratchReferences()
    {
        var refs=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        db.Read("""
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

    internal void ForgetScratch(WorkbenchTopic group, TopicCacheEntry entry) =>
        db.Exec("DELETE FROM topic_scratch WHERE id=$p0 AND topic=$p1 AND project=$p2 AND seal=$p3",
            entry.Id,group.Id,group.Project,entry.Seal);

    internal List<TopicCacheEntry> ProjectScratchEntries(string project) => db.Read("""
        SELECT id,owner,identity,seal FROM topic_scratch WHERE project=$p0 ORDER BY id
        """, r => new TopicCacheEntry(r.GetString(0), r.GetString(1), r.GetString(2), Optional(r, 3)), project);

    internal void ForgetProjectScratch(string project, TopicCacheEntry entry) =>
        db.Exec("DELETE FROM topic_scratch WHERE id=$p0 AND project=$p1", entry.Id, project);
}
