using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal enum ManualBatchResult { Unavailable, TooLarge, Offered }

internal sealed partial class WorkbenchStore
{
    // Receipts refer to the original first message. Membership is scoped to that window.
    private const string DeliveryCohort = """
        target=(SELECT target FROM inbox WHERE id=$p0)
        AND (id=$p0 AND delivery_batch IS NULL OR delivery_batch=$p0)
        """;

    private bool Batchable(InboxItem item, BatchSnapshot? snapshot) =>
        item.Source is not (InboxItem.RestartSource or InboxItem.InterruptRetrySource) && item.StalledReason==null &&
        (item.RetryCount==0 || item.DeliveryBatch!=null) &&
        item.NativeOffer!="priority" && (item.DeliveryBatch!=null || item.NativeOffer is not ("deferred" or "deferred-automatic")) &&
        (item.NativeOffer!="manual" || item.IsPaneInput) &&
        (snapshot != null ? !snapshot.Blocked.Contains(item.Id) : !IsContinuationHandoff(item.Id) && !ContinuationBlocks(item)) &&
        (item.Source!="peer-mailbox" || (snapshot?.AllowsPeer(item) ?? GroupTerminalAllowed(item)));

    private bool PtyOfferAvailable(InboxItem item, BatchSnapshot? snapshot) =>
        item.NativeOffer==null || item.NativeOffer=="batch-manual" || item.IsPaneInput && item.NativeOffer=="manual" ||
        (snapshot?.Compatible.Contains(item.Id) ?? AwaitingCompatibility(item.Id));

    private InboxDelivery PendingBatch(AgentWindow window,InboxItem head,bool native,bool enabled,BatchSnapshot? snapshot=null)
    {
        if (!enabled && head.DeliveryBatch==null || window.DedicatedReadOnly || (!window.AutoReceive && !head.IsPaneInput) ||
            head.State!="pending" || !Batchable(head,snapshot) || (!native && !PtyOfferAvailable(head,snapshot)) ||
            (native && head.Source=="peer-mailbox" && head.NativeOffer==null))
            return new([head]);

        bool Eligible(InboxItem item) => item.IsPaneInput==head.IsPaneInput && Batchable(item,snapshot) &&
            (native ? item.Source!="peer-mailbox" || item.NativeOffer!=null : PtyOfferAvailable(item,snapshot));
        var next=snapshot != null ? snapshot.Items[head.Target].SkipWhile(item=>item.Id!=head.Id).Skip(1)
            .Where(item=>item.State=="pending" && item.StalledReason==null && item.DeliveryBatch==head.DeliveryBatch)
            .Take(InboxDelivery.Limit-1) : Read($"""
            SELECT {InboxColumns} FROM inbox
            WHERE target=$p0 AND rowid>(SELECT rowid FROM inbox WHERE id=$p1)
              AND state='pending' AND acknowledged=0 AND stalled_reason IS NULL AND delivery_batch IS $p3
            ORDER BY rowid LIMIT $p2
            """,ReadInboxItem(),head.Target,head.Id,InboxDelivery.Limit-1,head.DeliveryBatch);
        return InboxDelivery.Pack(next.TakeWhile(Eligible).Prepend(head));
    }

    internal InboxDelivery PreviewPtyBatch(AgentWindow window,InboxItem item,bool force=false) =>
        PendingBatch(window,item,native:false,window.AutoBatch || force || item.NativeOffer=="batch-manual");

    internal bool ClaimPtyBatch(InboxDelivery expected,bool force=false,bool immediate=false)
    {
        bool changed=false;
        Atomic(()=>{
            var window=Window(expected.First.Target);
            var head=Preview(expected.Id);
            if (!window.Online || Topic(window.TopicId).Status!="active" || head.Acknowledged ||
                immediate && window.ReceiveMode!="immediate" && !head.IsPaneInput) return;
            var plan=PreviewPtyBatch(window,head,force);
            if (!plan.IsBatch || !plan.Items.Select(item=>item.Id).SequenceEqual(expected.Items.Select(item=>item.Id))) return;
            foreach(var item in plan.Items) SaveBatchClaim(item,plan.Id,pointer:true);
            changed=true;
        });
        return changed;
    }

    private void SaveBatchClaim(InboxItem item,string anchor,bool pointer)
    {
        Exec("""
            UPDATE inbox SET state='writing',native_offer=$p1,native_offered_at=unixepoch(),
                last_attempt_at=unixepoch(),wake_requested=0,stalled_reason=NULL,delivery_batch=$p2
            WHERE id=$p0
            """,item.Id,pointer?"pty-pointer":"claimed",anchor);
    }

    private InboxDelivery TakeOfferedBatch(AgentWindow window,InboxItem head,bool batch)
    {
        if (head.DeliveryBatch is { } anchor && head.NativeOffer=="pty-pointer")
        {
            // The pointer already announced a batch. Claim the remaining authorized items together.
            var notified=Read($"""
                SELECT {InboxColumns} FROM inbox WHERE target=$p0 AND delivery_batch=$p1 AND acknowledged=0
                  AND native_offer='pty-pointer' AND state IN ('writing','delivery_uncertain') ORDER BY rowid
                """,ReadInboxItem(),window.Id,anchor);
            var items=notified.Where(item=>!ContinuationBlocks(item) &&
                (item.Source!="peer-mailbox" || GroupTerminalAllowed(item))).ToArray();
            return new(items);
        }
        return PendingBatch(window,head,native:true,batch || head.NativeOffer=="batch-manual");
    }

    internal InboxItem? ManualBatchHead(AgentWindow window) =>
        window.Online && window.AutoReceive && !window.DedicatedReadOnly ? Automatic(window.Id).SingleOrDefault() : null;

    internal bool CanMergeBatch(AgentWindow window) => ManualBatchHead(window) is { } head &&
        PendingBatch(window,head,native:window.PlatformInbox,enabled:true).IsBatch;

    internal ManualBatchResult OfferManualBatch(string target,string id)
    {
        var result=ManualBatchResult.Unavailable;
        Atomic(()=>{
            var window=Window(target);
            var head=ManualBatchHead(window);
            if (head==null || head.Id!=id) return;
            var plan=PendingBatch(window,head,native:window.PlatformInbox,enabled:true);
            if (!plan.IsBatch)
            {
                if (plan.LimitedByBytes) result=ManualBatchResult.TooLarge;
                return;
            }
            if (Exec("UPDATE inbox SET native_offer='batch-manual',native_offered_at=unixepoch() WHERE id=$p0",id)==1)
                result=ManualBatchResult.Offered;
        });
        return result;
    }
}
