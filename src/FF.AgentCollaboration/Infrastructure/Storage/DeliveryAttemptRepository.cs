using FF.AgentCollaboration.Domain;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class DeliveryAttemptRepository(StoreSession db)
{
    internal UnreadDelivery? UnreadDeliveries(string window)
    {
        // 专用审阅窗口只能获知当前获授权的审阅任务。
        if (new PeerAccessRepository(db).DedicatedReader(window)) return null;
        return db.Read("""
            SELECT count(*) OVER (),id,sender FROM inbox
            WHERE target=$p0 AND acknowledged=0 AND state IN ('pending','delivery_uncertain')
            ORDER BY rowid LIMIT 1
            """,r=>new UnreadDelivery(r.GetInt32(0),r.GetString(1),r.GetString(2),null),window)
            .SingleOrDefault() is { } pending
            ? pending with { ClaimableId=new DeliveryClaimRepository(db).NativeOffer(window,null,includePtyPointer:true,activePull:true) } : null;
    }

    private const string LastAttempt = "max(coalesce(inbox.last_attempt_at,0),coalesce(inbox.native_offered_at,0),coalesce(unixepoch(inbox.created_at),0))";

    private const string DueDeliveryCandidates = $"""
        FROM inbox JOIN windows w ON inbox.target=w.id JOIN topics t ON t.id=w.topic_id
        WHERE inbox.acknowledged=0 AND inbox.stalled_reason IS NULL AND w.closed=0 AND w.online=1 AND t.status='active'
          AND inbox.source<>'{InboxItem.InterruptRetrySource}'
          AND (w.auto_receive=1 OR inbox.source=$p3 OR inbox.native_offer IN ('manual','deferred','priority'))
          AND (inbox.state IN ('writing','delivery_uncertain') OR
              inbox.state='pending' AND inbox.native_offer IN ('queued','immediate','manual','deferred','deferred-automatic','priority'))
          AND {LastAttempt}<=$p0-$p1*(1 << min(inbox.retry_count,$p2-1))
          AND NOT EXISTS(SELECT 1 FROM session_continuation j WHERE j.id=inbox.id AND j.stage='handoff')
          AND NOT EXISTS(SELECT 1 FROM inbox earlier WHERE earlier.delivery_batch=inbox.delivery_batch
              AND earlier.acknowledged=0 AND earlier.stalled_reason IS NULL AND earlier.rowid<inbox.rowid
              AND earlier.state IN ('writing','delivery_uncertain'))
        """;

    internal List<string> DueDeliveryTargets(long now,int delay,int limit) =>
        db.Read($"SELECT DISTINCT inbox.target {DueDeliveryCandidates}",r=>r.GetString(0),now,delay,limit,InboxItem.PaneUser);

    internal DeliveryAttempt? NextDueDelivery(string target,long now,int delay,int limit,bool canRetryPointer) => db.Read($"""
        SELECT inbox.id,inbox.target,inbox.state,inbox.native_offer,inbox.retry_count,{LastAttempt} AS attempt
        {DueDeliveryCandidates}
          AND inbox.target=$p4
          AND ($p5=1 OR inbox.native_offer IS NOT 'pty-pointer' OR inbox.retry_count >= $p2)
        ORDER BY attempt,inbox.rowid LIMIT 1
        """,r=>new DeliveryAttempt(r.GetString(0),r.GetString(1),r.GetString(2),Optional(r,3),r.GetInt32(4),r.GetInt64(5)),
        now,delay,limit,InboxItem.PaneUser,target,canRetryPointer).SingleOrDefault();

    private const string UnchangedDelivery = $"""
        id=$p0 AND target=$p1 AND state=$p2 AND native_offer IS $p3 AND retry_count=$p4
        AND {LastAttempt}=$p5 AND acknowledged=0 AND stalled_reason IS NULL
        AND EXISTS(SELECT 1 FROM windows w JOIN topics t ON t.id=w.topic_id
           WHERE w.id=inbox.target AND w.online=1 AND w.closed=0 AND t.status='active'
             AND (w.auto_receive=1 OR inbox.source='workbench-pane-user' OR inbox.native_offer IN ('manual','deferred','priority')))
        """;

    internal bool RenewDelivery(DeliveryAttempt attempt,bool pointer)
    {
        bool changed=false;
        var item=new InboxRepository(db).Preview(attempt.Id);
        changed=db.Exec($"""
            UPDATE inbox SET retry_count=retry_count+1,last_attempt_at=unixepoch(),
                state='pending',native_offer=CASE WHEN $p6=1 THEN NULL ELSE native_offer END
            WHERE {UnchangedDelivery}
            """,attempt.Id,attempt.Target,attempt.State,attempt.Offer,attempt.Count,attempt.AttemptedAt,pointer)==1;
        if (changed && pointer && item.DeliveryBatch is { } anchor)
            db.Exec("""
                UPDATE inbox SET retry_count=retry_count+1,last_attempt_at=unixepoch(),state='pending',native_offer=NULL
                WHERE delivery_batch=$p0 AND target=$p1 AND native_offer='pty-pointer' AND acknowledged=0
                  AND stalled_reason IS NULL AND state IN ('writing','delivery_uncertain')
                """,anchor,attempt.Target);
        return changed;
    }

    internal bool StallDelivery(DeliveryAttempt attempt,string reason)
    {
        bool changed=false;
        bool notify=reason=="retry-limit";
        if (db.Exec($"UPDATE inbox SET state='delivery_uncertain',stalled_reason=$p6 WHERE {UnchangedDelivery}",
            attempt.Id,attempt.Target,attempt.State,attempt.Offer,attempt.Count,attempt.AttemptedAt,reason)!=1) return changed;
        changed=true;
        var item=new InboxRepository(db).Preview(attempt.Id);
        if (item.DeliveryBatch is { } anchor)
            db.Exec("""
                UPDATE inbox SET state='delivery_uncertain',stalled_reason=$p2,stall_notified=CASE WHEN $p4=1 THEN 1 ELSE stall_notified END
                WHERE delivery_batch=$p0 AND target=$p1 AND id<>$p3 AND acknowledged=0
                  AND state IN ('writing','delivery_uncertain')
                """,anchor,attempt.Target,reason,item.Id,notify);
        if (!notify || db.Exec("UPDATE inbox SET stall_notified=1 WHERE id=$p0 AND stall_notified=0",attempt.Id)==0) return changed;
        var target=new WindowRepository(db).Window(attempt.Target);
        string note=$"发给 @{target.Name} 的消息 {attempt.Id[..8]} 已滞留（自动补推已达上限）。可在窗格重推或撤回。";
        var topic=new TopicRepository(db).Topic(target.TopicId);
        new ChatPostRepository(db).SaveChat(Guid.NewGuid().ToString("N"),new("workbench-system","工作台",topic.Id,topic.Project),note,[]);
        if (item.Source is not {Length:32} source) return changed;
        string? senderTopic=db.Read("SELECT topic_id FROM windows WHERE id=$p0 AND topic_id<>$p1",r=>r.GetString(0),source,topic.Id).SingleOrDefault();
        if (senderTopic!=null && new TopicRepository(db).Topic(senderTopic) is {Status:"active"} origin)
            new ChatPostRepository(db).SaveChat(Guid.NewGuid().ToString("N"),new("workbench-system","工作台",origin.Id,origin.Project),note,[]);
        return changed;
    }

    internal void RetryStalledDelivery(string target,string id)
    {
        if (db.Exec("""
            UPDATE inbox SET state='pending',native_offer='manual',native_offered_at=unixepoch(),
                last_attempt_at=NULL,retry_count=0,stalled_reason=NULL,delivery_batch=NULL
            WHERE id=$p0 AND target=$p1 AND state='delivery_uncertain' AND acknowledged=0 AND stalled_reason IS NOT NULL
              AND EXISTS(SELECT 1 FROM windows w JOIN topics t ON t.id=w.topic_id WHERE w.id=$p1 AND w.closed=0 AND t.status='active')
            """,id,target)!=1) throw new WorkbenchError("消息已处理或当前不可重推",WorkbenchFailure.Conflict);
    }
}
