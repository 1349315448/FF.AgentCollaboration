using System.Text.Json;
using System.Text;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using Microsoft.Data.Sqlite;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class InboxRepository(StoreSession db)
{
    internal const string InboxColumns = """
        id,target,sender,text,files,document,return_hint,state,document_ref,
        (SELECT t.name FROM windows s JOIN topics t ON t.id=s.topic_id
         WHERE s.id=inbox.source AND s.topic_id<>inbox.topic_id),source,acknowledged,reply_to,final_reply,native_offer,reply_policy,
        retry_count,stalled_reason,delivery_batch
        """;

    internal Func<SqliteDataReader, InboxItem> ReadInboxItem()
    {
        string directory = new StorageDirectoryRepository(db).Handoffs;
        return row =>
        {
            string? reference = Optional(row, 8);
            bool managed = row.GetBoolean(5);
            string? path = managed ? StorageDirectoryRepository.DocumentPath(directory, reference ?? row.GetString(0)) : reference;
            return new(row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3),
                JsonSerializer.Deserialize<string[]>(row.GetString(4))!, path, Optional(row, 6), row.GetString(7))
            { ProjectDocument = !managed && reference != null, FromTopic = Optional(row, 9), Source = row.GetString(10), Acknowledged = row.GetBoolean(11), ReplyTo = Optional(row, 12), FinalReply = row.IsDBNull(13) ? null : row.GetBoolean(13), NativeOffer = Optional(row,14), ExplicitReplyPolicy = Optional(row,15),
                RetryCount=row.GetInt32(16),StalledReason=Optional(row,17),DeliveryBatch=Optional(row,18) };
        };
    }

    internal object? LatestDelivery(string target) => db.Read("""
        SELECT id,state,native_offer,acknowledged,retry_count,stalled_reason,delivered_by FROM inbox WHERE target=$p0 ORDER BY rowid DESC LIMIT 1
    """,row=>(object)new {id=row.GetString(0),state=row.GetString(1),channel=Optional(row,2),ignored=row.GetBoolean(3)&&row.GetString(1)!="cancelled",
        retryCount=row.GetInt32(4),stalledReason=Optional(row,5),deliveredBy=Optional(row,6)},target).SingleOrDefault();

    internal List<InboxItem> Inbox(string target) => db.Read($"""
        SELECT {InboxColumns} FROM inbox
        WHERE target=$p0 AND state IN ('pending','writing','delivery_uncertain') AND acknowledged=0 ORDER BY rowid
        """, ReadInboxItem(), target);

    // 忽略保留原投递状态和文档，同时阻止尚未认领的消息写入终端。
    internal void Acknowledge(string target, string id)
    {
        if (db.Exec("UPDATE inbox SET acknowledged=1 WHERE target=$p0 AND id=$p1 AND state IN ('pending','delivery_uncertain')", target, id) == 0)
            throw new WorkbenchError("这条消息当前无法忽略", WorkbenchFailure.Conflict);
    }

    internal int AcknowledgeAll(string target) =>
        db.Exec("UPDATE inbox SET acknowledged=1 WHERE target=$p0 AND acknowledged=0 AND state IN ('pending','delivery_uncertain')", target);

    internal InboxItem Preview(string id) => db.Read($"SELECT {InboxColumns} FROM inbox WHERE id=$p0",
        ReadInboxItem(), id).SingleOrDefault() ?? throw new WorkbenchError("消息不存在", WorkbenchFailure.NotFound);

    // 后台话题的消息可能在相邻两次快照之间送达。动画仅需要最近的收发端和状态。
    internal List<HandoffRoute> RecentHandoffs() => db.Read("""
        SELECT i.id,i.source,i.target,i.state,i.acknowledged,coalesce(p.topic,w.topic_id),i.topic_id,p.id
        FROM (SELECT * FROM inbox ORDER BY rowid DESC LIMIT 30) i
        LEFT JOIN windows w ON w.id=i.source
        LEFT JOIN chat_delivery d ON d.id=i.id AND d.remote=0 LEFT JOIN chat_post p ON p.id=d.post
        UNION ALL
        SELECT p.id,p.source,$p0,'delivered',0,p.topic,original.topic,p.id
        FROM (SELECT id,source,topic,reply_to FROM chat_post ORDER BY rowid DESC LIMIT 30) p
        JOIN chat_post original ON original.id=p.reply_to WHERE p.topic<>original.topic
        """, row => new HandoffRoute(row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3),
            row.GetBoolean(4),Optional(row,5),Optional(row,6),Optional(row,7)),InboxItem.ChatUser);

    // 当前话题的收件及各发件窗口各取指定条数，合并后按插入顺序展示。
    internal List<TimelineEntry> Timeline(string topic, int recent) => db.Read("""
        WITH recent(seq) AS (
            SELECT seq FROM (SELECT rowid AS seq FROM inbox WHERE topic_id=$p0 ORDER BY rowid DESC LIMIT $p1)
            UNION
            SELECT i.rowid FROM windows w JOIN inbox i ON i.rowid IN
                (SELECT rowid FROM inbox WHERE source=w.id ORDER BY rowid DESC LIMIT $p1) WHERE w.topic_id=$p0
        )
        SELECT i.id,i.source,i.target,CASE WHEN s.topic_id<>$p0 THEN st.name||'/'||i.sender ELSE i.sender END,
               CASE WHEN i.topic_id<>$p0 THEN tt.name||'/'||t.name ELSE t.name END,substr(i.text,1,96),i.state,strftime('%Y-%m-%dT%H:%M:%SZ',i.created_at),i.acknowledged,
               i.document=1 OR i.document_ref IS NOT NULL,
               CASE WHEN i.acknowledged=0 THEN
                   CASE WHEN i.state='delivered' AND i.work_state='queued' THEN 'received' ELSE i.work_state END
               END
        FROM recent r JOIN inbox i ON i.rowid=r.seq JOIN windows t ON t.id=i.target JOIN topics tt ON tt.id=i.topic_id
        LEFT JOIN windows s ON s.id=i.source LEFT JOIN topics st ON st.id=s.topic_id ORDER BY r.seq DESC LIMIT $p1
        """, row => new TimelineEntry(row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3),
            row.GetString(4), row.GetString(5), row.GetString(6), Optional(row, 7), row.GetBoolean(8), row.GetBoolean(9),Optional(row,10)), topic, recent);

    internal InboxItem Pending(string target, string id) => db.Read($"""
        SELECT {InboxColumns} FROM inbox WHERE id=$p0 AND target=$p1 AND state='pending' AND acknowledged=0
        """, ReadInboxItem(), id, target).SingleOrDefault() ?? throw new WorkbenchError("这条消息已处理或不存在", WorkbenchFailure.Conflict);

    internal List<string> WakeTargets() => db.Read("""
        SELECT DISTINCT i.target FROM inbox i JOIN windows w ON w.id=i.target JOIN topics t ON t.id=w.topic_id
        WHERE i.wake_requested=1 AND i.state='pending' AND i.acknowledged=0
          AND w.closed=0 AND w.online=0 AND w.auto_receive=1 AND t.status='active'
        """, row => row.GetString(0));

    internal bool TakeWake(string target) => db.Exec("""
        UPDATE inbox SET wake_requested=0 WHERE target=$p0 AND wake_requested=1 AND state='pending' AND acknowledged=0
          AND EXISTS (SELECT 1 FROM windows w JOIN topics t ON t.id=w.topic_id WHERE w.id=$p0 AND w.closed=0
                      AND w.online=0 AND w.auto_receive=1 AND t.status='active')
        """, target) > 0;

    internal void ClearWake(string target) => db.Exec("UPDATE inbox SET wake_requested=0 WHERE target=$p0 AND wake_requested=1", target);

    internal List<InboxItem> Automatic(string? target=null) => db.Read($"""
        SELECT {InboxColumns} FROM inbox WHERE rowid IN (
            SELECT seq FROM (
            SELECT i.rowid AS seq,row_number() OVER (PARTITION BY i.target
                ORDER BY CASE WHEN i.native_offer='priority' THEN 0 WHEN i.source=$p0 THEN 1 ELSE 2 END,i.rowid) AS position
            FROM inbox AS i JOIN windows AS w ON w.id=i.target JOIN topics t ON t.id=i.topic_id AND t.status='active'
            WHERE i.state='pending' AND i.acknowledged=0 AND i.stalled_reason IS NULL AND w.closed=0 AND w.online=1
            AND ($p1 IS NULL OR i.target=$p1)
            AND (w.auto_receive=1 OR i.source=$p0 OR i.native_offer='manual' OR EXISTS(SELECT 1 FROM session_continuation j WHERE j.id=i.id AND j.stage='handoff'))
            AND NOT EXISTS(SELECT 1 FROM session_continuation j WHERE j.window_id=w.id AND j.id!=i.id
                AND (j.stage='starting' OR j.stage='handoff' AND NOT EXISTS(
                    SELECT 1 FROM inbox handoff WHERE handoff.id=j.id AND handoff.state='delivered')))
            ) WHERE position=1
        ) ORDER BY rowid
        """, ReadInboxItem(), InboxItem.PaneUser,target);

    internal bool MarkTaskGuidance(string grant,AgentWindow window,string id) => db.Exec("""
        UPDATE inbox SET guidance_shown=1 WHERE id=$p0 AND target=$p1 AND topic_id=$p2
            AND state='writing' AND acknowledged=0 AND guidance_shown=0
            AND EXISTS(SELECT 1 FROM windows w WHERE w.id=inbox.target AND w.topic_id=inbox.topic_id
                AND w.grant_hash=$p3 AND w.closed=0 AND w.online=1)
        """,id,window.Id,window.TopicId,WindowRepository.Hash(grant))==1;
}
