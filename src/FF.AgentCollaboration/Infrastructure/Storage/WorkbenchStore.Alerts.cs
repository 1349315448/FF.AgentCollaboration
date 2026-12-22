using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    // Keep only routing metadata. Pending cards use their authoritative status, not this event history.
    private void InitializeAlerts() => Exec("""
        CREATE TABLE IF NOT EXISTS workbench_alert(
            id TEXT PRIMARY KEY, post TEXT NOT NULL, kind TEXT NOT NULL, sender TEXT NOT NULL,
            created_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now'))
        );
        CREATE INDEX IF NOT EXISTS workbench_alert_post ON workbench_alert(post);
        CREATE INDEX IF NOT EXISTS alert_interrupts ON workbench_alert(created_at DESC) WHERE kind='interrupt';
        CREATE TRIGGER IF NOT EXISTS workbench_alert_cleanup AFTER DELETE ON chat_post
        BEGIN DELETE FROM workbench_alert WHERE post=OLD.id; END;
        """);

    private void RecordAlert(string post,string kind,string sender) =>
        Exec("INSERT INTO workbench_alert(id,post,kind,sender) VALUES($p0,$p0,$p1,$p2)",post,kind,sender);

    private void RecordCompletion(string delivery) => Exec("""
        INSERT OR IGNORE INTO workbench_alert(id,post,kind,sender)
        SELECT d.id,d.post,'completed',d.name FROM chat_delivery d
        JOIN chat_post p ON p.id=d.post WHERE d.id=$p0 AND p.source='workbench-user'
        """,delivery);

    internal List<WorkbenchAlert> WorkbenchAlerts() => Read("""
        WITH recent AS (
            SELECT id,post,kind,sender,created_at FROM workbench_alert WHERE kind!='interrupt' ORDER BY rowid DESC LIMIT 30
        ), stops AS (
            SELECT id,post,kind,sender,created_at FROM workbench_alert WHERE kind='interrupt' ORDER BY created_at DESC LIMIT 30
        ), items AS (
            SELECT c.id,c.id post,'approval' kind,c.name sender,p.created_at
            FROM user_confirmations c JOIN chat_post p ON p.id=c.id WHERE c.status='pending'
            UNION ALL SELECT * FROM recent
            UNION ALL SELECT * FROM stops
        )
        SELECT a.id,a.kind,t.project,t.id,t.name,a.sender,a.post,a.created_at
        FROM items a JOIN chat_post p ON p.id=a.post JOIN topics t ON t.id=p.topic
        WHERE t.status='active' ORDER BY a.created_at DESC,a.id
        """,r=>new WorkbenchAlert(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),
            r.GetString(5),r.GetString(1) switch {
                "approval"=>"待审批", "interrupt"=>"异常停工", "reply"=>"回复了你", _=>"任务完成"
            },r.GetString(6),r.GetString(7)));
}
