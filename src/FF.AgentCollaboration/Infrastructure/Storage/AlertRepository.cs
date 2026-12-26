using FF.AgentCollaboration.Domain;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class AlertRepository(StoreSession db)
{
    internal void RecordAlert(string post,string kind,string sender) =>
        db.Exec("INSERT INTO workbench_alert(id,post,kind,sender) VALUES($p0,$p0,$p1,$p2)",post,kind,sender);

    internal void RecordCompletion(string delivery) => db.Exec("""
        INSERT OR IGNORE INTO workbench_alert(id,post,kind,sender)
        SELECT d.id,d.post,'completed',d.name FROM chat_delivery d
        JOIN chat_post p ON p.id=d.post WHERE d.id=$p0 AND p.source='workbench-user'
        """,delivery);

    internal List<WorkbenchAlert> WorkbenchAlerts() => db.Read("""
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
