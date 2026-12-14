using System.Text.Json;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializeChatTraces() => Exec("""
        CREATE TABLE IF NOT EXISTS chat_trace(
            id INTEGER PRIMARY KEY, window_id TEXT NOT NULL,generation TEXT NOT NULL,turn INTEGER NOT NULL,
            shared INTEGER NOT NULL,hidden INTEGER NOT NULL,complete INTEGER NOT NULL,
            thought_ms INTEGER NOT NULL,counts TEXT NOT NULL,failed INTEGER NOT NULL,
            answer TEXT,truncated INTEGER NOT NULL,UNIQUE(window_id,generation,turn));
        CREATE TABLE IF NOT EXISTS chat_trace_link(
            receipt TEXT NOT NULL,trace INTEGER NOT NULL,PRIMARY KEY(receipt,trace));
        CREATE INDEX IF NOT EXISTS chat_trace_reverse ON chat_trace_link(trace);
        """);

    private void CleanChatTraces() => Exec("""
        DELETE FROM chat_trace_link WHERE NOT EXISTS
            (SELECT 1 FROM chat_delivery d JOIN inbox i ON i.id=d.id WHERE d.id=chat_trace_link.receipt);
        DELETE FROM chat_trace WHERE NOT EXISTS(SELECT 1 FROM chat_trace_link l WHERE l.trace=chat_trace.id);
        """);

    // Never infer a receipt from terminal text. Validate every constituent, including non-chat inputs.
    internal (string Topic,bool Visible)? SaveChatTrace(string window,string grant,string generation,long turn,TurnOrigin origin,TraceSnapshot? snapshot)
    {
        (string Topic,bool Visible)? result=null;
        Atomic(()=>{
            var rows=Read("""
                SELECT d.id,d.topic,p.topic,w.topic_id,
                    i.delivery_batch IS NULL OR NOT EXISTS(
                        SELECT 1 FROM inbox b WHERE b.delivery_batch=i.delivery_batch AND b.target=i.target
                        AND b.id NOT IN (SELECT value FROM json_each($p0)))
                FROM json_each($p0) j
                JOIN inbox i ON i.id=j.value AND i.target=$p1 AND i.state='delivered'
                JOIN windows w ON w.id=i.target AND w.grant_hash=$p2 AND i.delivered_run=w.grant_hash||':'||coalesce(w.session,'')
                JOIN chat_delivery d ON d.id=i.id AND d.target=i.target AND d.remote=0
                JOIN chat_post p ON p.id=d.post
                """,r=>(Id:r.GetString(0),Topic:r.GetString(1),Post:r.GetString(2),Window:r.GetString(3),Whole:r.GetBoolean(4)),
                JsonSerializer.Serialize(origin.Ids),window,grant);
            if (rows.Count==0) return;
            string group=rows[0].Window;
            bool hide=origin.Private || rows.Count!=origin.Ids.Length || rows.Any(r=>!r.Whole || r.Topic!=group || r.Post!=group);
            var data=hide?null:snapshot;
            Exec("""
                INSERT INTO chat_trace(window_id,generation,turn,shared,hidden,complete,thought_ms,counts,failed,answer,truncated)
                VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p9,$p10)
                ON CONFLICT(window_id,generation,turn) DO UPDATE SET
                    shared=max(shared,excluded.shared), hidden=max(hidden,excluded.hidden),
                    complete=excluded.complete,thought_ms=excluded.thought_ms,counts=excluded.counts,
                    failed=excluded.failed,answer=CASE WHEN hidden=1 THEN NULL ELSE excluded.answer END,truncated=excluded.truncated
                """,window,generation,turn,origin.Ids.Length>1 || origin.Private,hide,data!=null,
                data?.ThoughtMs??0,data==null?"{}":JsonSerializer.Serialize(data.Counts),data?.Failed??0,data?.Answer,data?.Truncated??false);
            Exec("""
                INSERT OR IGNORE INTO chat_trace_link(receipt,trace)
                SELECT j.value,t.id FROM json_each($p0) j JOIN chat_trace t
                ON t.window_id=$p1 AND t.generation=$p2 AND t.turn=$p3
                """,JsonSerializer.Serialize(rows.Select(r=>r.Id)),window,generation,turn);
            result=(group,!hide && Read("SELECT hidden FROM chat_trace WHERE window_id=$p0 AND generation=$p1 AND turn=$p2",
                r=>!r.GetBoolean(0),window,generation,turn).Single());
        });
        return result;
    }

    internal List<TraceRow> ChatTraces(string topic,string[] ids,bool detail=false) => Read($"""
        SELECT d.id,d.post,t.window_id,t.generation,t.turn,t.shared,t.hidden,t.complete,t.answer IS NOT NULL,
            t.thought_ms,t.counts,t.failed,{(detail?"t.answer":"NULL")},t.truncated
        FROM json_each($p1) j CROSS JOIN chat_delivery d ON d.id=j.value AND d.topic=$p0 AND d.remote=0
        JOIN chat_post p ON p.id=d.post AND p.topic=$p0
        JOIN inbox i ON i.id=d.id AND i.target=d.target
        JOIN windows w ON w.id=d.target AND w.topic_id=$p0
        JOIN chat_trace t ON t.window_id=d.target AND t.id=(
            SELECT l.trace FROM chat_trace_link l WHERE l.receipt=d.id ORDER BY l.trace DESC LIMIT 1)
        """,r=>new TraceRow(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetInt64(4),
            r.GetBoolean(5),r.GetBoolean(6),r.GetBoolean(7),r.GetBoolean(8),
            new(r.GetInt64(9),JsonSerializer.Deserialize<Dictionary<string,int>>(r.GetString(10))!,
                r.GetInt32(11),Optional(r,12),r.GetBoolean(13))),topic,JsonSerializer.Serialize(ids));
}
