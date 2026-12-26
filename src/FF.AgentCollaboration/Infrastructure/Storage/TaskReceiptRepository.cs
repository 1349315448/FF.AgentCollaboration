using FF.AgentCollaboration.Domain;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class TaskReceiptRepository(StoreSession db)
{
    internal sealed record ReceivedTask(string Id, string Source, string? State, bool ExpectsReply);

    internal Dictionary<string, (string GrantHash, long ReportedAt)> WorkingTaskActivity(string? topic = null, string? window = null) => db.Read($"""
        SELECT i.target,w.grant_hash,coalesce(max(i.working_reported_at),0) FROM inbox i
        JOIN windows w ON w.id=i.target AND w.topic_id=i.topic_id
        JOIN topics t ON t.id=w.topic_id AND t.status='active'
        WHERE w.online=1 AND w.closed=0 AND i.state='delivered' AND i.work_state='working' AND i.acknowledged=0
          AND i.working_run=w.grant_hash||':'||coalesce(w.session,'')
          AND ($p0 IS NULL OR w.topic_id=$p0) AND ($p1 IS NULL OR w.id=$p1)
          AND {InterruptRepository.NoPendingDownstreamReply}
        GROUP BY i.target,w.grant_hash
        """,r=>(Window:r.GetString(0),GrantHash:r.GetString(1),ReportedAt:r.GetInt64(2)),topic,window)
        .ToDictionary(row=>row.Window,row=>(row.GrantHash,row.ReportedAt),StringComparer.Ordinal);

    internal ReceivedTask ReceivedTaskFor(string window, string reference)
    {
        if (reference.Length is not (8 or 32) || !reference.All(Uri.IsHexDigit))
            throw new WorkbenchError("请提供消息的 MSG_ID 或完整编号");
        var matches = db.Read("""
            SELECT id,source,work_state,CASE WHEN reply_policy IS NULL THEN return_hint IS NOT NULL ELSE reply_policy<>'none' END
            FROM inbox
            WHERE target=$p0 AND id GLOB $p1 AND acknowledged=0 AND work_state IS NOT NULL
            AND state IN ('writing','delivered','delivery_uncertain')
            AND (delivery_batch IS NULL OR native_offer IS NOT 'pty-pointer')
            AND NOT EXISTS(SELECT 1 FROM fed_incoming f JOIN fed_grant g ON g.id=f.grant_id
                           WHERE f.local=inbox.id AND (g.status<>'approved' OR g.paused=1)) LIMIT 2
            """, r => new ReceivedTask(r.GetString(0), r.GetString(1), Optional(r,2), r.GetBoolean(3)), window, reference.ToLowerInvariant() + (reference.Length == 8 ? "*" : ""));
        if (matches.Count > 1) throw new WorkbenchError("短编号重复，请使用完整消息编号", WorkbenchFailure.Conflict);
        var task = matches.SingleOrDefault() ?? throw new WorkbenchError("找不到本窗口可回执的任务",WorkbenchFailure.Forbidden);
        if (new PeerAccessRepository(db).DedicatedReader(window) && new PeerMailRepository(db).CurrentPeerRequest(window) != task.Id)
            throw new WorkbenchError("仅可回执当前外部审阅任务",WorkbenchFailure.Forbidden);
        return task;
    }

    internal string ReportTask(string grant, string reference, string status)
    {
        if (status is not ("working" or "replying" or "need_info" or "completed")) throw new WorkbenchError("协作状态应为 working、replying、need_info 或 completed");
        var task = ReceivedTaskFor(new WindowRepository(db).Caller(grant).Id,reference);
        ConfirmTaskDelivered(task.Id);
        if (task.ExpectsReply && status=="completed") throw new WorkbenchError("这条任务要求回信，请关联原消息发送最终结果");
        SetTaskState(task.Id,status);
        if (status=="completed" && task.Source==InboxItem.ChatUser) new AlertRepository(db).RecordCompletion(task.Id);
        return status;
    }

    // 接收方只要用原 MSG_ID 回信或上报状态，就说明消息已确定送达，解除待核对状态。
    internal void ConfirmTaskDelivered(string id)
    {
        string? batch=db.Read("SELECT delivery_batch FROM inbox WHERE id=$p0 AND native_offer='claimed'",r=>Optional(r,0),id).SingleOrDefault();
        var confirmed=db.Read($"""
            UPDATE inbox SET state='delivered',delivered_run={DeliveryClaimRepository.InboxTargetRun},
                delivered_by=CASE WHEN $p1 IS NOT NULL THEN 'batch' ELSE delivered_by END,
                stalled_reason=CASE WHEN $p1 IS NOT NULL THEN NULL ELSE stalled_reason END
            WHERE (id=$p0 OR delivery_batch=$p1 AND native_offer='claimed' AND target=(SELECT target FROM inbox WHERE id=$p0))
              AND state IN ('writing','delivery_uncertain') AND acknowledged=0
            RETURNING id
            """,r=>r.GetString(0),id,batch);
        foreach(string message in confirmed)
            db.Exec("""
                INSERT INTO fed_event(grant_id,id,kind,request_id,body)
                SELECT grant_id,lower(hex(randomblob(16))),'receipt',request,'delivery:delivered' FROM fed_incoming WHERE local=$p0
                """, message);
    }

    // 与业务回复、接收端状态和出站 SSE 事件共用调用方事务。
    private void SetTaskState(string id, string status)
    {
        ConfirmTaskDelivered(id);
        var previous=db.Read("SELECT work_state FROM inbox WHERE id=$p0", r=>Optional(r,0),id).SingleOrDefault();
        if (previous == null) return;
        if (previous!=status && previous is "completed" or "replied") throw new WorkbenchError("该任务已结案",WorkbenchFailure.Conflict);
        // A fresh report can confirm a historically working task in this terminal generation and session.
        if (status=="working")
            db.Exec($"""
                UPDATE inbox SET working_run={DeliveryClaimRepository.InboxTargetRun},
                    working_reported_at=$p1
                WHERE id=$p0
                """,id,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (previous == status) return;
        db.Exec("UPDATE inbox SET work_state=$p1 WHERE id=$p0",id,status);
        db.Exec("""
            INSERT INTO fed_event(grant_id,id,kind,request_id,body)
            SELECT grant_id,lower(hex(randomblob(16))),'receipt',request,'work:'||$p1 FROM fed_incoming WHERE local=$p0
            """,id,status);
        if (status == "working")
            db.Exec("""
                UPDATE fed_incoming SET reader_session=(SELECT w.engine||':'||w.session FROM windows w JOIN inbox i ON i.target=w.id WHERE i.id=$p0)
                WHERE local=$p0 AND active>0
                """,id);
        if (status is "completed" or "replied")
            db.Exec("UPDATE fed_incoming SET active=0 WHERE local=$p0",id);
    }

    internal void RecordTaskReply(ReceivedTask task, bool final)
    {
        ConfirmTaskDelivered(task.Id);
        if (task.State is "completed" or "replied") throw new WorkbenchError("该任务已结案",WorkbenchFailure.Conflict);
        if (final) SetTaskState(task.Id,task.ExpectsReply ? "replied" : "completed");
        else if (task.State != "need_info") SetTaskState(task.Id,"working");
    }
}
