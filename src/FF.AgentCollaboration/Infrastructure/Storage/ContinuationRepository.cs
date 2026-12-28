using System.Text.Json;
using FF.AgentCollaboration.Domain;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class ContinuationRepository(StoreSession db)
{
    private const long HandoffRequestTtlSeconds = 1800;
    private sealed record HandoffRequestTicket(string Engine, string Session, string GrantHash, long RequestedAt);
    private static string HandoffRequestKey(string windowId) => "handoff_request." + windowId;

    private string? CurrentGrantHash(string windowId) =>
        db.Read("SELECT grant_hash FROM windows WHERE id=$p0 AND closed=0", r => Optional(r, 0), windowId).SingleOrDefault();

    internal void MarkHandoffRequested(string windowId)
    {
        var window = new WindowRepository(db).Window(windowId);
        string? grantHash = CurrentGrantHash(windowId);
        if (window.Session == null || string.IsNullOrEmpty(grantHash))
            throw new WorkbenchError("当前会话未就绪，无法登记交接请求", WorkbenchFailure.Conflict);
        var ticket = new HandoffRequestTicket(window.Engine, window.Session, grantHash, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        new SettingRepository(db).SetSetting(HandoffRequestKey(windowId), JsonSerializer.Serialize(ticket));
    }

    internal void ClearHandoffRequest(string windowId) =>
        new SettingRepository(db).SetSetting(HandoffRequestKey(windowId), "");

    private HandoffRequestTicket? ReadTicket(string windowId)
    {
        string? raw = new SettingRepository(db).Setting(HandoffRequestKey(windowId));
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try { return JsonSerializer.Deserialize<HandoffRequestTicket>(raw); }
        catch (JsonException) { return null; }
    }

    internal bool HasPendingHandoffRequest(string windowId)
    {
        var window = new WindowRepository(db).Window(windowId);
        return HasValidTicket(window);
    }

    private bool HasValidTicket(AgentWindow window)
    {
        var ticket = ReadTicket(window.Id);
        if (ticket == null) return false;
        string? grantHash = CurrentGrantHash(window.Id);
        long age = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - ticket.RequestedAt;
        bool valid = ticket.Engine == window.Engine &&
            ticket.Session == window.Session &&
            !string.IsNullOrEmpty(grantHash) &&
            ticket.GrantHash == grantHash &&
            age is >= 0 and <= HandoffRequestTtlSeconds;
        if (!valid) ClearHandoffRequest(window.Id);
        return valid;
    }

    internal (string Status, string? Id) ScheduleSessionContinuation(string grant, decimal? usage, string? compaction,
        string? summary, string? knowledgePath, string? title = null)
    {
        var caller = new WindowRepository(db).Caller(grant);
        if (new PeerAccessRepository(db).DedicatedReader(caller.Id))
            throw new WorkbenchError("专用审阅会话不能自动接续", WorkbenchFailure.Forbidden);
        bool userRequested = HasValidTicket(caller);
        if (!userRequested)
        {
            if (usage == null && compaction != "context_limit") return ("usage_unknown", null);
            if (usage < 80) return ("continue_current", null);
            if (usage < 90) return ("checkpoint", null);
            if (compaction is null or "untried") return ("prefer_native_compaction", null);
        }
        string validatedSummary = WorkbenchInput.Text(summary, "新会话交接摘要", 12000);
        return ("awaiting_idle", ScheduleContinuation(caller, validatedSummary, knowledgePath, title));
    }

    internal string ScheduleManualContinuation(string windowId, string summary, string? title = null)
    {
        var window = new WindowRepository(db).Window(windowId);
        return ScheduleContinuation(window, summary, null, title);
    }

    private string ScheduleContinuation(AgentWindow caller, string summary, string? knowledgePath, string? title)
    {
        string id = "";
        if (new PeerAccessRepository(db).DedicatedReader(caller.Id)) throw new WorkbenchError("专用审阅会话不能自动接续", WorkbenchFailure.Forbidden);
        var topic = new TopicRepository(db).Topic(caller.TopicId);
        if (caller.Session == null || topic.Status != "active")
            throw new WorkbenchError("当前会话尚未绑定，或小组已归档", WorkbenchFailure.Conflict);
        using var engine = Engines.Engine.Create(caller.Engine, caller.Project);
        if (!engine.CreatesSessionBeforeLaunch || !engine.Capabilities.Allows("new") || !engine.Capabilities.Allows("resume"))
            throw new WorkbenchError("当前引擎的会话编号暂无法在启动前确定，请使用原生压缩或手动新建会话");
        string? existing = db.Read("""
            SELECT id FROM session_continuation WHERE window_id=$p0 AND stage IN ('queued','starting','handoff')
            """, row => row.GetString(0), caller.Id).SingleOrDefault();
        if (existing != null) { ClearHandoffRequest(caller.Id); id = existing; return id; }
        long sequence = db.Read("SELECT count(*)+2 FROM session_continuation WHERE window_id=$p0", row => row.GetInt64(0), caller.Id).Single();
        string resolvedTitle = SessionTitles.WithStatus(title, active: true, $"{topic.Name}-{caller.Name}-{sequence:D2}");
        id = Guid.NewGuid().ToString("N");
        db.Exec("""
            INSERT INTO session_continuation(id,window_id,engine,old_session,old_title,title,summary,knowledge_path)
            VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7)
            """, id, caller.Id, caller.Engine, caller.Session, caller.SessionTitle, resolvedTitle, summary, knowledgePath);
        ClearHandoffRequest(caller.Id);
        return id;
    }

    internal void RecordHandoffWarning(AgentWindow window, string message) =>
        new ChatPostRepository(db).SaveChat(Guid.NewGuid().ToString("N"), new(InboxItem.RestartSource, "会话接续", window.TopicId, window.Project), message, []);

    internal List<SessionContinuation> SessionContinuations() => db.Read("""
        SELECT j.id,j.window_id,j.engine,j.old_session,j.old_title,j.title,j.summary,j.knowledge_path,j.new_session,j.stage,j.started_at
        FROM session_continuation j JOIN windows w ON w.id=j.window_id AND w.closed=0
        JOIN topics t ON t.id=w.topic_id AND t.status='active'
        WHERE j.stage IN ('queued','starting','handoff') ORDER BY j.rowid
        """,r=>new SessionContinuation(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),
        Optional(r,4),r.GetString(5),r.GetString(6),Optional(r,7),Optional(r,8),r.GetString(9),r.IsDBNull(10)?null:r.GetInt64(10)));

    internal int UnsettledDeliveryCount(string window) => db.Read("""
        SELECT count(*) FROM inbox WHERE target=$p0 AND acknowledged=0 AND
            (state IN ('writing','delivery_uncertain') OR (state='pending' AND native_offer IS NOT NULL))
        """,r=>r.GetInt32(0),window).Single();

    internal bool HasUnsettledDelivery(string window) => UnsettledDeliveryCount(window) > 0;

    internal void StartContinuation(SessionContinuation job,string next,bool force=false)
    {
        if (job.OldSession==next || (!force && HasUnsettledDelivery(job.Window)) ||
            db.Exec("UPDATE session_continuation SET new_session=$p1,stage='starting',started_at=unixepoch() WHERE id=$p0 AND stage='queued'",job.Id,next)!=1)
            throw new WorkbenchError("有在途消息或会话接续已改变，稍后重新检查",WorkbenchFailure.Conflict);
        new WindowRepository(db).Offline(job.Window);
    }

    internal bool CancelContinuation(string windowId)
    {
        var active=db.Read("SELECT id FROM session_continuation WHERE window_id=$p0 AND stage IN ('queued','starting','handoff')",
            r=>r.GetString(0),windowId);
        ClearHandoffRequest(windowId);
        if (active.Count==0) return false;
        db.Exec("UPDATE session_continuation SET stage='failed' WHERE window_id=$p0 AND stage IN ('queued','starting','handoff')",windowId);
        foreach (string id in active)
            db.Exec("UPDATE inbox SET acknowledged=1 WHERE id=$p0 AND state='pending'",id);
        return true;
    }

    internal bool IsContinuationHandoff(string id) => db.Read("""
        SELECT 1 FROM session_continuation WHERE id=$p0 AND stage='handoff'
        """,_=>true,id).Any();

    internal void ResetContinuation(SessionContinuation job) =>
        db.Exec("UPDATE session_continuation SET stage='queued',new_session=NULL,started_at=NULL WHERE id=$p0 AND stage='starting'",job.Id);

    internal void ReleaseContinuation(SessionContinuation job,AgentWindow window)
    {
        if (window.Session==null || window.Session!=job.NewSession ||
            db.Exec("UPDATE session_continuation SET stage='handoff' WHERE id=$p0 AND stage='starting'",job.Id)!=1) return;
        const string sender="会话接续";
        string text="你刚打开新会话。以下是你在原会话写的交接摘要。核对当前任务，按摘要继续。"+
            (job.KnowledgePath!=null ? "\n个人知识库记录："+job.KnowledgePath : "")+"\n\n"+job.Summary;
        new ChatPostRepository(db).SaveChat(job.Id,new(InboxItem.RestartSource,sender,window.TopicId,window.Project),text,[]);
        new ChatPostRepository(db).LinkChat(job.Id,job.Id,window.TopicId,window.Id,window.Name);
        db.Exec("""
            INSERT INTO inbox(id,source,target,sender,text,files,document,state,topic_id,created_at,work_state)
            VALUES($p0,$p1,$p2,$p3,$p4,'[]',0,'pending',$p5,CURRENT_TIMESTAMP,'queued')
            """,job.Id,InboxItem.RestartSource,window.Id,sender,text,window.TopicId);
    }

    internal string? ContinuationDelivery(SessionContinuation job) => db.Read("""
        SELECT CASE WHEN acknowledged=1 THEN 'ignored' ELSE state END FROM inbox WHERE id=$p0
        """,r=>r.GetString(0),job.Id).SingleOrDefault();

    internal void FinishContinuation(SessionContinuation job,bool complete)
    {
        db.Exec("UPDATE session_continuation SET stage=$p1 WHERE id=$p0",job.Id,complete?"archived":"failed");
        if (!complete) db.Exec("UPDATE inbox SET acknowledged=1 WHERE id=$p0 AND state='pending'",job.Id);
    }
}
