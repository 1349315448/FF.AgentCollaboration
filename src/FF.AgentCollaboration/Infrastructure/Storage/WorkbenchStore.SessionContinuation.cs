using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed record SessionContinuation(string Id,string Window,string Engine,string OldSession,string? OldTitle,
    string Title,string Summary,string? KnowledgePath,string? NewSession,string Stage,long? StartedAt);

internal sealed partial class WorkbenchStore
{
    private void InitializeSessionContinuation() => Exec("""
        CREATE TABLE IF NOT EXISTS session_continuation(
            id TEXT PRIMARY KEY, window_id TEXT NOT NULL, engine TEXT NOT NULL, old_session TEXT NOT NULL,
            old_title TEXT, title TEXT NOT NULL, summary TEXT NOT NULL, knowledge_path TEXT, new_session TEXT,
            stage TEXT NOT NULL DEFAULT 'queued', started_at INTEGER
        );
        CREATE UNIQUE INDEX IF NOT EXISTS session_continuation_active ON session_continuation(window_id)
            WHERE stage IN ('queued','starting','handoff');
        """);

    internal string ScheduleSessionContinuation(string grant,string summary,string? knowledgePath)
    {
        string id="";
        Atomic(() =>
        {
            var caller=Caller(grant);
            if (DedicatedReader(caller.Id)) throw new WorkbenchError("专用审阅会话不能自动接续",WorkbenchFailure.Forbidden);
            var topic=Topic(caller.TopicId);
            if (caller.Session==null || topic.Status!="active")
                throw new WorkbenchError("当前会话尚未绑定，或小组已归档",WorkbenchFailure.Conflict);
            using var engine=Engines.Engine.Create(caller.Engine,caller.Project);
            if (!engine.CreatesSessionBeforeLaunch || !engine.Capabilities.Allows("new") || !engine.Capabilities.Allows("resume"))
                throw new WorkbenchError("当前引擎的会话编号暂无法在启动前确定，请使用原生压缩或手动新建会话");
            string? existing=Read("""
                SELECT id FROM session_continuation WHERE window_id=$p0 AND stage IN ('queued','starting','handoff')
                """,row=>row.GetString(0),caller.Id).SingleOrDefault();
            if (existing!=null) { id=existing; return; }
            long sequence=Read("SELECT count(*)+2 FROM session_continuation WHERE window_id=$p0",row=>row.GetInt64(0),caller.Id).Single();
            id=Guid.NewGuid().ToString("N");
            Exec("""
                INSERT INTO session_continuation(id,window_id,engine,old_session,old_title,title,summary,knowledge_path)
                VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7)
                """,id,caller.Id,caller.Engine,caller.Session,caller.SessionTitle,$"{topic.Name} · {caller.Name} · {sequence:D2}",summary,knowledgePath);
        });
        return id;
    }

    internal List<SessionContinuation> SessionContinuations() => Read("""
        SELECT j.id,j.window_id,j.engine,j.old_session,j.old_title,j.title,j.summary,j.knowledge_path,j.new_session,j.stage,j.started_at
        FROM session_continuation j JOIN windows w ON w.id=j.window_id AND w.closed=0
        JOIN topics t ON t.id=w.topic_id AND t.status='active'
        WHERE j.stage IN ('queued','starting','handoff') ORDER BY j.rowid
        """,r=>new SessionContinuation(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),
        Optional(r,4),r.GetString(5),r.GetString(6),Optional(r,7),Optional(r,8),r.GetString(9),r.IsDBNull(10)?null:r.GetInt64(10)));

    internal bool HasUnsettledDelivery(string window) => Read("""
        SELECT 1 FROM inbox WHERE target=$p0 AND acknowledged=0 AND
            (state IN ('writing','delivery_uncertain') OR (state='pending' AND native_offer IS NOT NULL)) LIMIT 1
        """,_=>true,window).Any();

    internal void StartContinuation(SessionContinuation job,string next) => Atomic(() =>
    {
        if (job.OldSession==next || HasUnsettledDelivery(job.Window) ||
            Exec("UPDATE session_continuation SET new_session=$p1,stage='starting',started_at=unixepoch() WHERE id=$p0 AND stage='queued'",job.Id,next)!=1)
            throw new WorkbenchError("有在途消息或会话接续已改变，稍后重新检查",WorkbenchFailure.Conflict);
        Offline(job.Window);
    });

    internal bool IsContinuationHandoff(string id) => Read("""
        SELECT 1 FROM session_continuation WHERE id=$p0 AND stage='handoff'
        """,_=>true,id).Any();

    internal void ResetContinuation(SessionContinuation job) =>
        Exec("UPDATE session_continuation SET stage='queued',new_session=NULL,started_at=NULL WHERE id=$p0 AND stage='starting'",job.Id);

    internal void ReleaseContinuation(SessionContinuation job,AgentWindow window) => Atomic(() =>
    {
        if (window.Session==null || window.Session!=job.NewSession ||
            Exec("UPDATE session_continuation SET stage='handoff' WHERE id=$p0 AND stage='starting'",job.Id)!=1) return;
        const string sender="会话接续";
        string text="你刚打开新会话。以下是你在原会话写的交接摘要。核对当前任务，按摘要继续。"+
            (job.KnowledgePath!=null ? "\n个人知识库记录："+job.KnowledgePath : "")+"\n\n"+job.Summary;
        SaveChat(job.Id,new(InboxItem.RestartSource,sender,window.TopicId,window.Project),text,[]);
        LinkChat(job.Id,job.Id,window.TopicId,window.Id,window.Name);
        Exec("""
            INSERT INTO inbox(id,source,target,sender,text,files,document,state,topic_id,created_at,work_state)
            VALUES($p0,$p1,$p2,$p3,$p4,'[]',0,'pending',$p5,CURRENT_TIMESTAMP,'queued')
            """,job.Id,InboxItem.RestartSource,window.Id,sender,text,window.TopicId);
    });

    internal string? ContinuationDelivery(SessionContinuation job) => Read("""
        SELECT CASE WHEN acknowledged=1 THEN 'ignored' ELSE state END FROM inbox WHERE id=$p0
        """,r=>r.GetString(0),job.Id).SingleOrDefault();

    internal void FinishContinuation(SessionContinuation job,bool complete) => Atomic(() =>
    {
        Exec("UPDATE session_continuation SET stage=$p1 WHERE id=$p0",job.Id,complete?"archived":"failed");
        if (!complete) Exec("UPDATE inbox SET acknowledged=1 WHERE id=$p0 AND state='pending'",job.Id);
    });
}
