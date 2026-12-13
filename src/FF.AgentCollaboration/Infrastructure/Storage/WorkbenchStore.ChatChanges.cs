namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    // CLI 和宿主可以从不同连接写入。每个话题只留一个水位，与业务事务一起提交或回滚。
    private void InitializeChatChanges()
    {
        Exec("""
            CREATE TABLE IF NOT EXISTS chat_revision(topic TEXT PRIMARY KEY, revision INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS chat_revision_order ON chat_revision(revision);
            """);
        foreach (var action in new[] {"INSERT","UPDATE","DELETE"})
        {
            var row=action=="DELETE" ? "OLD" : "NEW";
            void Track(string table,string topic) => Exec($"""
                CREATE TRIGGER IF NOT EXISTS sync_{table}_{action} AFTER {action} ON {table}
                BEGIN
                    INSERT INTO chat_revision(topic,revision)
                    VALUES(coalesce({topic},''),(SELECT coalesce(max(revision),0)+1 FROM chat_revision))
                    ON CONFLICT(topic) DO UPDATE SET revision=excluded.revision;
                END;
                """);
            foreach (var table in new[] {"chat_post","user_confirmations","fed_mail"})
                Track(table,$"{row}.topic");
            // 跨组消息、批量回执与联邦记录可能在多个群显示。空话题表示刷新所有群。
            Track("chat_delivery",$"CASE WHEN {row}.topic=(SELECT topic FROM chat_post WHERE id={row}.post) THEN {row}.topic END");
            Track("inbox",$"""
                CASE WHEN {row}.source!='peer-mailbox'
                    AND NOT EXISTS(SELECT 1 FROM windows WHERE id={row}.source AND topic_id<>{row}.topic_id)
                    AND NOT EXISTS(SELECT 1 FROM chat_delivery d JOIN chat_post p ON p.id=d.post
                                   WHERE d.id={row}.id AND (p.topic<>{row}.topic_id OR d.topic<>{row}.topic_id))
                    THEN {row}.topic_id END
                """);
            foreach (var table in new[] {"fed_group_mail","fed_chat_outbox","fed_outbox","fed_received","update_authorization"})
                Track(table,"NULL");
        }
    }

    internal List<(string Topic,long Revision)> ChatChanges(long since) => Read(
        "SELECT topic,revision FROM chat_revision WHERE revision>$p0 ORDER BY revision",
        row=>(row.GetString(0),row.GetInt64(1)),since);
}
