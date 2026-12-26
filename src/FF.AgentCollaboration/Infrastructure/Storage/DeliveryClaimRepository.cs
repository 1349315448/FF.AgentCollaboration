using System.Text.Json;
using System.Text;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using Microsoft.Data.Sqlite;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class DeliveryClaimRepository(StoreSession db)
{
    // 授权领取与送达分开。发给 CLI 的通知只包含编号，已撤回、停用或跨窗的消息始终不可领取。
    internal bool OfferNativeMessage(InboxItem item, string mode) => db.Exec("""
        UPDATE inbox SET native_offer=$p2,native_offered_at=unixepoch() WHERE id=$p0 AND target=$p1 AND state='pending' AND acknowledged=0
        AND native_offer IS NOT $p2 AND native_offer IS NOT 'priority' AND (native_offer IS NOT 'manual' OR $p2='manual')
        AND EXISTS(SELECT 1 FROM windows w JOIN topics t ON t.id=w.topic_id WHERE w.id=inbox.target
            AND w.online=1 AND w.closed=0 AND ($p2='manual' OR (w.auto_receive=1 AND t.status='active' AND w.receive_mode=$p2)))
        """,item.Id,item.Target,mode)>0;

    internal string? NativeOffer(string window, string? messageId, bool includePtyPointer = false, bool activePull = false)
    {
        string? active=new PeerAccessRepository(db).DedicatedReader(window) ? new PeerMailRepository(db).CurrentPeerRequest(window) : null;
        return db.Read($"""
        SELECT i.id FROM inbox i JOIN windows w ON w.id=i.target JOIN topics t ON w.topic_id=t.id
        WHERE i.target=$p0 AND ($p1 IS NULL OR i.id=$p1) AND i.acknowledged=0 AND w.online=1 AND w.closed=0
        AND ($p4=0 OR i.source<>'{InboxItem.InterruptRetrySource}' OR
             coalesce(w.active_terminal_mode,'native')<>'platform' AND w.engine<>'dsh'
             AND (i.native_offer='pty-pointer' OR i.native_offer=w.receive_mode))
        AND (i.stalled_reason IS NULL OR $p4=1 AND i.native_offer='pty-pointer')
        AND (($p2=1 AND i.native_offer='pty-pointer' AND i.state IN ('writing','delivery_uncertain') AND ($p3 IS NULL OR i.id=$p3))
            OR ($p3 IS NULL AND i.state='pending' AND (i.native_offer IN ('manual','deferred','priority','batch-manual') OR
                ((i.native_offer=w.receive_mode OR i.native_offer='deferred-automatic' OR $p4=1 AND i.native_offer IS NULL)
                 AND w.auto_receive=1 AND t.status='active'))))
        ORDER BY CASE WHEN i.native_offer='priority' THEN 0 WHEN i.source=$p5 THEN 1 ELSE 2 END,i.rowid LIMIT 1
        """,row=>row.GetString(0),window,messageId,includePtyPointer,active,activePull,InboxItem.PaneUser).SingleOrDefault();
    }

    internal string? NextNativeOffer(string grant) => NativeOffer(new WindowRepository(db).Caller(grant).Id,null);

    internal InboxDelivery? TakeNativeMessage(string grant, string? messageId, bool activePull = false, bool batch=false)
    {
        InboxDelivery? delivery = null;
        var window = new WindowRepository(db).Caller(grant);
        if (messageId != null)
        {
            string reference = messageId.Length == 8 && messageId.All(Uri.IsHexDigit)
                ? messageId.ToLowerInvariant() + "*" : WorkbenchInput.Id(messageId);
            var matches = db.Read("""
                SELECT id FROM inbox WHERE target=$p0 AND id GLOB $p1 AND acknowledged=0
                AND (state='pending' OR native_offer='pty-pointer' AND state IN ('writing','delivery_uncertain'))
                LIMIT 2
                """,r=>r.GetString(0),window.Id,reference);
            if (matches.Count > 1) throw new WorkbenchError("短编号重复，请使用完整消息编号",WorkbenchFailure.Conflict);
            messageId=matches.SingleOrDefault();
            if (messageId==null) return delivery;
        }
        while (NativeOffer(window.Id,messageId,includePtyPointer:true,activePull) is string id)
        {
            var offered=new InboxRepository(db).Preview(id);
            bool pointer=offered.NativeOffer=="pty-pointer";
            if (pointer && new InterruptRepository(db).CancelUnavailableInterruptRetry(offered)) continue;
            if (pointer && offered.Source=="peer-mailbox" && !new GroupRosterRepository(db).GroupTerminalAllowed(offered))
            {
                db.Exec("UPDATE inbox SET acknowledged=1 WHERE id=$p0",id);
                continue;
            }
            var combined=new DeliveryBatchRepository(db).TakeOfferedBatch(window,offered,batch && (activePull || window.AutoBatch));
            if (combined.Items.Count==0) return delivery;
            if (combined.IsBatch || offered.DeliveryBatch!=null)
            {
                foreach(var item in combined.Items) new DeliveryBatchRepository(db).SaveBatchClaim(item,combined.Id,pointer:false);
                delivery=combined;
                return delivery;
            }
            if (!pointer && !ClaimPending(offered)) return delivery;
            db.Exec("UPDATE inbox SET state='writing',native_offer='claimed',native_offered_at=unixepoch(),stalled_reason=NULL WHERE id=$p0",id);
            delivery=new([offered]);
            return delivery;
        }
        return delivery;
    }

    internal bool ClaimMessage(string id, bool automatic, bool immediate = false, bool pointer = false)
    {
        bool claimed = false;
        var pending = db.Read($"""
            SELECT {InboxRepository.InboxColumns} FROM inbox WHERE id=$p0 AND state='pending' AND acknowledged=0 AND stalled_reason IS NULL
            AND EXISTS(SELECT 1 FROM windows w JOIN topics t ON t.id=w.topic_id
                WHERE w.id=inbox.target AND w.online=1 AND w.closed=0
                AND ($p1=0 OR (w.auto_receive=1 AND t.status='active' AND ($p2=0 OR w.receive_mode='immediate'))))
            """,new InboxRepository(db).ReadInboxItem(),id,automatic,immediate).SingleOrDefault();
        if (pending != null && (pending.NativeOffer is null or "batch-manual" || !automatic && pending.NativeOffer=="manual" || new DeliveryBatchRepository(db).AwaitingCompatibility(id)))
        {
            claimed = ClaimPending(pending);
            if (claimed) db.Exec("UPDATE inbox SET delivery_batch=NULL,native_offer=CASE WHEN $p1 THEN 'pty-pointer' ELSE native_offer END WHERE id=$p0",id,pointer);
        }
        return claimed;
    }

    private bool ClaimPending(InboxItem item)
    {
        if (new DeliveryBatchRepository(db).ContinuationBlocks(item)) return false;
        if (new InterruptRepository(db).CancelUnavailableInterruptRetry(item)) return false;
        if (item.Source=="peer-mailbox" && !new GroupRosterRepository(db).GroupTerminalAllowed(item))
        {
            db.Exec("UPDATE inbox SET acknowledged=1,wake_requested=0 WHERE id=$p0 AND state='pending'",item.Id);
            return false;
        }
        bool reader = item.Source == "peer-mailbox" && new PeerAccessRepository(db).DedicatedReader(item.Target);
        if (reader && new PeerMailRepository(db).CurrentPeerRequest(item.Target) != null) return false;
        db.Exec("UPDATE inbox SET state='writing',wake_requested=0,last_attempt_at=unixepoch() WHERE id=$p0",item.Id);
        if (reader) db.Exec("UPDATE fed_incoming SET active=1 WHERE local=$p0",item.Id);
        return true;
    }

    internal int ReconcileNativeClaims() => db.Exec("""
        UPDATE inbox SET state='delivery_uncertain' WHERE native_offer='claimed' AND state='writing'
          AND native_offered_at<=unixepoch()-30
        """);

    internal InboxItem WithdrawPaneMessage(string window,string id,bool edit)
    {
        InboxItem? item=null;
        if (db.Exec("""
            UPDATE inbox SET state='cancelled',acknowledged=1,wake_requested=0 WHERE id=$p0 AND target=$p1
            AND acknowledged=0 AND (state='pending' OR state='delivery_uncertain' AND stalled_reason IS NOT NULL)
            AND ($p2=0 OR source=$p3 AND state='pending')
            """,id,window,edit,InboxItem.PaneUser)!=1)
            throw new WorkbenchError("消息已领取、已撤回或不属于当前窗格",WorkbenchFailure.Conflict);
        item=new InboxRepository(db).Preview(id);
        return item!;
    }

    internal void PrioritizeNativeMessage(string grant,string id,bool automatic=false)
    {
        var window=new WindowRepository(db).Caller(grant);
        if (!window.PlatformInbox || automatic && (!window.SupportsImmediateReceive || window.ReceiveMode!="immediate") || db.Exec("""
            UPDATE inbox SET native_offer='priority',native_offered_at=unixepoch()
            WHERE id=$p0 AND target=$p1 AND state='pending' AND acknowledged=0 AND stalled_reason IS NULL
              AND ($p2=0 OR $p3=1 OR source=$p4)
            """,id,window.Id,automatic,window.AutoReceive,InboxItem.PaneUser)!=1)
            throw new WorkbenchError("消息已领取、已撤回或不属于当前窗格",WorkbenchFailure.Conflict);
        db.Exec("UPDATE inbox SET native_offer='manual' WHERE target=$p0 AND id<>$p1 AND native_offer='priority'",window.Id,id);
    }

    internal void ReturnSteerClaim(string grant,string id,bool manuallyOffered)
    {
        var window=new WindowRepository(db).Caller(grant);
        db.Exec($"""
            UPDATE inbox SET state='pending',native_offer=$p2,native_offered_at=unixepoch()
            WHERE {DeliveryBatchRepository.DeliveryCohort} AND target=$p1 AND state='writing' AND native_offer='claimed'
            """,id,window.Id,manuallyOffered?"deferred":"deferred-automatic");
    }

    internal void UpdateDshClaim(string grant,string id,bool failed)
    {
        var caller=new WindowRepository(db).Caller(grant);
        if (!caller.PlatformInbox) throw new WorkbenchError("此窗口未启用平台终端收件",WorkbenchFailure.Forbidden);
        if (failed)
            db.Exec($"""
                UPDATE inbox SET state='delivery_uncertain' WHERE {DeliveryBatchRepository.DeliveryCohort} AND target=$p1
                  AND native_offer='claimed' AND state='writing'
                """,id,caller.Id);
        else
            db.Exec($"""
                UPDATE inbox SET native_offered_at=unixepoch() WHERE {DeliveryBatchRepository.DeliveryCohort} AND target=$p1
                  AND native_offer='claimed' AND state='writing'
                """,id,caller.Id);
    }

    internal const string InboxTargetRun = "(SELECT grant_hash||':'||coalesce(session,'') FROM windows WHERE id=inbox.target)";

    internal void FinishNativeMessage(string id, bool written) => db.Exec($"""
        UPDATE inbox SET state=$p1,stalled_reason=CASE WHEN $p1='delivered' THEN NULL ELSE stalled_reason END,
            delivered_run=CASE WHEN $p1='delivered' THEN {InboxTargetRun} ELSE delivered_run END,
            delivered_by=CASE WHEN $p1='delivered' AND delivery_batch IS NOT NULL THEN 'batch' ELSE delivered_by END
        WHERE {DeliveryBatchRepository.DeliveryCohort} AND native_offer='claimed' AND state IN ('writing','delivery_uncertain')
        """,id,written ? "delivered" : "delivery_uncertain");

    internal void ConfirmNativeRead(string grant,string id,bool steered=false)
    {
        var caller=new WindowRepository(db).Caller(grant);
        if (db.Exec($"""
            UPDATE inbox SET state='delivered',
                delivered_run=CASE WHEN state='delivered' THEN delivered_run ELSE {InboxTargetRun} END,
                delivered_by=CASE
                WHEN delivery_batch IS NOT NULL THEN CASE WHEN $p2=1 THEN 'batch-steer' ELSE 'batch' END
                WHEN $p2=1 THEN 'steer' ELSE delivered_by END,stalled_reason=NULL
            WHERE {DeliveryBatchRepository.DeliveryCohort} AND target=$p1 AND native_offer='claimed'
            AND state IN ('writing','delivery_uncertain','delivered')
            """,id,caller.Id,steered)==0) throw new WorkbenchError("没有本窗口已领取的消息",WorkbenchFailure.Conflict);
    }

    internal void FinishMessage(string id, string state) =>
        db.Exec($"""
            UPDATE inbox SET state=$p1,delivered_run=CASE WHEN $p1='delivered' THEN {InboxTargetRun} ELSE delivered_run END
            WHERE id=$p0 AND state='writing'
            """, id, state);

    internal void MarkPointerSent(string id) =>
        db.Exec($"UPDATE inbox SET state='delivery_uncertain' WHERE {DeliveryBatchRepository.DeliveryCohort} AND state='writing' AND native_offer='pty-pointer'",id);

    internal void MarkNativeQueued(string id) =>
        db.Exec("UPDATE inbox SET state='delivery_uncertain',native_offer='cli-queued' WHERE id=$p0 AND state='writing'", id);

    internal bool ConfirmLateReceipt(string id) =>
        db.Exec($"""
            UPDATE inbox SET state='delivered',delivered_run={InboxTargetRun},stalled_reason=NULL
            WHERE id=$p0 AND state='delivery_uncertain' AND acknowledged=0 AND native_offer IS NOT 'pty-pointer' AND native_offer IS NOT 'claimed'
            """, id) == 1;

    internal bool NeedsDeliveryReview(string id) =>
        db.Read("SELECT 1 FROM inbox WHERE id=$p0 AND state='delivery_uncertain' AND acknowledged=0", _=>true,id).Any();
}
