using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal enum ManualBatchResult { Unavailable, TooLarge, Offered }

internal sealed partial class WorkbenchStore
{
    internal InboxDelivery PreviewPtyBatch(AgentWindow window,InboxItem item,bool force=false) =>
        ReadSnapshot(() => new DeliveryBatchRepository(Db).PreviewPtyBatch(window, item, force));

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

    private void SaveBatchClaim(InboxItem item,string anchor,bool pointer) =>
        Atomic(() => new DeliveryBatchRepository(Db).SaveBatchClaim(item, anchor, pointer));

    internal InboxItem? ManualBatchHead(AgentWindow window) =>
        ReadSnapshot(() => new DeliveryBatchRepository(Db).ManualBatchHead(window));

    internal bool CanMergeBatch(AgentWindow window) =>
        ReadSnapshot(() => new DeliveryBatchRepository(Db).CanMergeBatch(window));

    internal ManualBatchResult OfferManualBatch(string target,string id) =>
        Atomic(() => new DeliveryBatchRepository(Db).OfferManualBatch(target, id));
}
