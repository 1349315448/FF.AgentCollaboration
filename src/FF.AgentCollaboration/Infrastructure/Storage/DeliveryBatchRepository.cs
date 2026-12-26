using System.Text.Json;
using System.Text;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using Microsoft.Data.Sqlite;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class DeliveryBatchRepository(StoreSession db)
{
    // Receipts refer to the original first message. Membership is scoped to that window.
    internal const string DeliveryCohort = """
        target=(SELECT target FROM inbox WHERE id=$p0)
        AND (id=$p0 AND delivery_batch IS NULL OR delivery_batch=$p0)
        """;

    private bool Batchable(InboxItem item, BatchSnapshot? snapshot) =>
        item.Source is not (InboxItem.RestartSource or InboxItem.InterruptRetrySource) && item.StalledReason==null &&
        (item.RetryCount==0 || item.DeliveryBatch!=null) &&
        item.NativeOffer!="priority" && (item.DeliveryBatch!=null || item.NativeOffer is not ("deferred" or "deferred-automatic")) &&
        (item.NativeOffer!="manual" || item.IsPaneInput) &&
        (snapshot != null ? !snapshot.Blocked.Contains(item.Id) : !new ContinuationRepository(db).IsContinuationHandoff(item.Id) && !ContinuationBlocks(item)) &&
        (item.Source!="peer-mailbox" || (snapshot?.AllowsPeer(item) ?? new GroupRosterRepository(db).GroupTerminalAllowed(item)));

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
            .Take(InboxDelivery.Limit-1) : db.Read($"""
            SELECT {InboxRepository.InboxColumns} FROM inbox
            WHERE target=$p0 AND rowid>(SELECT rowid FROM inbox WHERE id=$p1)
              AND state='pending' AND acknowledged=0 AND stalled_reason IS NULL AND delivery_batch IS $p3
            ORDER BY rowid LIMIT $p2
            """,new InboxRepository(db).ReadInboxItem(),head.Target,head.Id,InboxDelivery.Limit-1,head.DeliveryBatch);
        return InboxDelivery.Pack(next.TakeWhile(Eligible).Prepend(head));
    }

    internal InboxDelivery PreviewPtyBatch(AgentWindow window,InboxItem item,bool force=false) =>
        PendingBatch(window,item,native:false,window.AutoBatch || force || item.NativeOffer=="batch-manual");

    internal void SaveBatchClaim(InboxItem item,string anchor,bool pointer)
    {
        db.Exec("""
            UPDATE inbox SET state='writing',native_offer=$p1,native_offered_at=unixepoch(),
                last_attempt_at=unixepoch(),wake_requested=0,stalled_reason=NULL,delivery_batch=$p2
            WHERE id=$p0
            """,item.Id,pointer?"pty-pointer":"claimed",anchor);
    }

    internal InboxDelivery TakeOfferedBatch(AgentWindow window,InboxItem head,bool batch)
    {
        if (head.DeliveryBatch is { } anchor && head.NativeOffer=="pty-pointer")
        {
            // The pointer already announced a batch. Claim the remaining authorized items together.
            var notified=db.Read($"""
                SELECT {InboxRepository.InboxColumns} FROM inbox WHERE target=$p0 AND delivery_batch=$p1 AND acknowledged=0
                  AND native_offer='pty-pointer' AND state IN ('writing','delivery_uncertain') ORDER BY rowid
                """,new InboxRepository(db).ReadInboxItem(),window.Id,anchor);
            var items=notified.Where(item=>!ContinuationBlocks(item) &&
                (item.Source!="peer-mailbox" || new GroupRosterRepository(db).GroupTerminalAllowed(item))).ToArray();
            return new(items);
        }
        return PendingBatch(window,head,native:true,batch || head.NativeOffer=="batch-manual");
    }

    internal InboxItem? ManualBatchHead(AgentWindow window) =>
        window.Online && window.AutoReceive && !window.DedicatedReadOnly ? new InboxRepository(db).Automatic(window.Id).SingleOrDefault() : null;

    internal bool CanMergeBatch(AgentWindow window) => ManualBatchHead(window) is { } head &&
        PendingBatch(window,head,native:window.PlatformInbox,enabled:true).IsBatch;

    internal ManualBatchResult OfferManualBatch(string target,string id)
    {
        var result=ManualBatchResult.Unavailable;
        var window=new WindowRepository(db).Window(target);
        var head=ManualBatchHead(window);
        if (head==null || head.Id!=id) return result;
        var plan=PendingBatch(window,head,native:window.PlatformInbox,enabled:true);
        if (!plan.IsBatch)
        {
            if (plan.LimitedByBytes) result=ManualBatchResult.TooLarge;
            return result;
        }
        if (db.Exec("UPDATE inbox SET native_offer='batch-manual',native_offered_at=unixepoch() WHERE id=$p0",id)==1)
            result=ManualBatchResult.Offered;
        return result;
    }

    // CodeBuddy 改走兼容投递，升级前留下的频道 offer 仍可认领。
    internal bool AwaitingCompatibility(string id) => db.Read("""
        SELECT 1 FROM inbox i JOIN windows w ON w.id=i.target WHERE i.id=$p0 AND i.state='pending'
        AND i.acknowledged=0 AND w.engine<>'dsh' AND COALESCE(w.active_terminal_mode,'native')<>'platform'
        AND (w.engine='codebuddy' OR i.native_offered_at<=unixepoch()-15)
        """, r=>r.GetInt32(0),id).Count != 0;

    internal bool ContinuationBlocks(InboxItem item) =>
        db.Read("""
            SELECT 1 FROM session_continuation WHERE window_id=$p0 AND
                (stage='starting' OR stage='handoff' AND id!=$p1 AND NOT EXISTS(
                    SELECT 1 FROM inbox handoff WHERE handoff.id=session_continuation.id AND handoff.state='delivered'))
            """,_=>true,item.Target,item.Id).Any();

    // A snapshot only predicts availability. The actual claim rechecks authorization in its transaction.
    internal sealed class BatchSnapshot(StoreSession store,List<AgentWindow> agents, Dictionary<string,List<InboxItem>> items)
    {
        internal Dictionary<string,List<InboxItem>> Items => items;
        internal readonly HashSet<string> Blocked = [];
        internal readonly HashSet<string> Compatible = [];
        internal readonly Dictionary<string,(string Link,string? Sender)> Peers = [];
        private readonly Dictionary<string,(GroupRosterRepository.GroupLink Binding,GroupRoster Roster)> groups = [];

        internal bool AllowsPeer(InboxItem item)
        {
            if (!Peers.TryGetValue(item.Id,out var peer)) return true;
            if (!groups.TryGetValue(peer.Link,out var pair))
            {
                var binding = new GroupRosterRepository(store).Group(peer.Link);
                pair = (binding,new GroupRosterRepository(store).LocalGroupRoster(binding,new PeerAccessRepository(store).Grant(peer.Link),agents));
                groups.Add(peer.Link,pair);
            }
            return GroupRosterRepository.GroupTerminalAllowed(item,peer.Sender,pair.Binding,pair.Roster);
        }
    }

    internal (List<AgentWindow> Agents,Dictionary<string,List<InboxItem>> Items,HashSet<string> Mergeable)
        SnapshotInboxes()
    {
        var agents = new WindowRepository(db).Windows();
        var rows = db.Read($"""
            SELECT {InboxRepository.InboxColumns} FROM inbox
            WHERE state IN ('pending','writing','delivery_uncertain') AND acknowledged=0
              AND target IN (SELECT id FROM windows WHERE closed=0)
            ORDER BY rowid
            """,new InboxRepository(db).ReadInboxItem());
        var items = rows.GroupBy(item=>item.Target).ToDictionary(group=>group.Key,group=>group.ToList());
        var candidates = agents.Where(w=>w.Online && w.AutoReceive && !w.DedicatedReadOnly &&
            items.GetValueOrDefault(w.Id)?.Count>1).ToDictionary(w=>w.Id);
        HashSet<string> mergeable = [];
        if (candidates.Count==0) return (agents,items,mergeable);

        var batch = new BatchSnapshot(db,agents,items);
        var flags = db.Read("""
            SELECT i.id,
                EXISTS(SELECT 1 FROM session_continuation j WHERE j.id=i.id AND j.stage='handoff') OR
                EXISTS(SELECT 1 FROM session_continuation j WHERE j.window_id=i.target AND
                    (j.stage='starting' OR j.stage='handoff' AND j.id!=i.id AND NOT EXISTS(
                        SELECT 1 FROM inbox handoff WHERE handoff.id=j.id AND handoff.state='delivered'))),
                w.engine<>'dsh' AND coalesce(w.active_terminal_mode,'native')<>'platform'
                  AND (w.engine='codebuddy' OR i.native_offered_at<=unixepoch()-15),
                m.link,m.sender
            FROM inbox i JOIN windows w ON w.id=i.target
            LEFT JOIN fed_group_mail m ON i.source='peer-mailbox' AND m.inbox=i.id AND m.incoming=1
            WHERE i.state='pending' AND i.acknowledged=0 AND w.online=1 AND w.closed=0
            """,r=>(Id:r.GetString(0),Blocked:r.GetBoolean(1),Compatible:!r.IsDBNull(2) && r.GetBoolean(2),
                Link:Optional(r,3),Sender:Optional(r,4)));
        foreach(var flag in flags)
        {
            if(flag.Blocked) batch.Blocked.Add(flag.Id);
            if(flag.Compatible) batch.Compatible.Add(flag.Id);
            if(flag.Link!=null) batch.Peers.Add(flag.Id,(flag.Link,flag.Sender));
        }
        foreach(var head in new InboxRepository(db).Automatic())
            if(candidates.TryGetValue(head.Target,out var window) &&
                PendingBatch(window,head,window.PlatformInbox,true,batch).IsBatch)
                mergeable.Add(head.Target);
        return (agents,items,mergeable);
    }
}
