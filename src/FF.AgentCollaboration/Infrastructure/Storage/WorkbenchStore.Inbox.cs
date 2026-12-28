using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private AgentWindow Recipient(AgentWindow source, string targetAddress) =>
        ReadSnapshot(() => new HandoffRepository(Db).Recipient(source, targetAddress));

    internal InboxItem Send(string grant, string targetAddress, string message, IReadOnlyList<string> files,
        string? returnHint, string? document, bool supersedePrevious, string? replyTo = null, bool finalReply = true,
        string? replyPolicy = null, bool sameTopicOnly = false)
    {
        InboxItem? record = null;
        var createdDocuments = new List<string>();
        try
        {
            Atomic(() =>
            {
                var source = Caller(grant);
                var target = Recipient(source, targetAddress);
                if (sameTopicOnly && (target.TopicId != source.TopicId || source.DedicatedReadOnly || target.DedicatedReadOnly))
                    throw new WorkbenchError("仅支持当前小组的本机普通窗口",WorkbenchFailure.Forbidden);
                RequireGroupRoute(source,target);
                string? parent = null;
                if (replyTo != null)
                {
                    var task = ReceivedTaskFor(source.Id,replyTo);
                    if (task.Source!=target.Id) throw new WorkbenchError("回信目标应为原发件窗口",WorkbenchFailure.Forbidden);
                    RecordTaskReply(task, finalReply);
                    parent = task.Id;
                }
                record = EnqueueLocal(ChatPostRepository.ChatOrigin.From(source), target, message, files, returnHint, document, supersedePrevious, parent, finalReply, createdDocuments, replyPolicy: replyPolicy);
            });
            return record!;
        }
        catch
        {
            foreach (string path in createdDocuments) File.Delete(path);
            throw;
        }
    }

    internal void RequireBroadcastLeader(AgentWindow source) =>
        ReadSnapshot(() => new ChatRouteRepository(Db).RequireBroadcastLeader(source));

    private InboxItem EnqueueLocal(ChatPostRepository.ChatOrigin source, AgentWindow target, string message, IReadOnlyList<string> files,
        string? returnHint, string? document, bool supersedePrevious, string? parent, bool finalReply, List<string> createdDocuments,
        IReadOnlyList<string>? uploaded = null, string? messageId = null, string? replyPolicy = null) =>
        Atomic(() => new HandoffRepository(Db).EnqueueLocal(source, target, message, files, returnHint, document, supersedePrevious, parent, finalReply, createdDocuments, uploaded, messageId, replyPolicy));

    // [T05] 重发只产生新的待投递记录。权限、目标及原始内容在同一事务中确定。
    internal InboxItem Resend(string grant, string originalId, string? target, bool supersedePrevious)
        => ResendFrom(()=>Caller(grant),originalId,target,supersedePrevious);

    internal InboxItem ResendLocal(string originalId) =>
        ResendFrom(()=>Window(Preview(originalId).Source ?? ""), originalId, null, false);

    private InboxItem ResendFrom(Func<AgentWindow> sender, string originalId, string? target, bool supersedePrevious) =>
        Atomic(() => new HandoffRepository(Db).ResendFrom(sender, originalId, target, supersedePrevious));

    internal string Cancel(string grant, string? id, string? target) =>
        Atomic(() => new HandoffRepository(Db).Cancel(grant, id, target));

    internal string ReadDocument(string grant, string pathOrId) =>
        ReadSnapshot(() => new HandoffRepository(Db).ReadDocument(grant, pathOrId));

    internal object? LatestDelivery(string target) =>
        ReadSnapshot(() => new InboxRepository(Db).LatestDelivery(target));

    internal List<InboxItem> Inbox(string target) =>
        ReadSnapshot(() => new InboxRepository(Db).Inbox(target));

    internal void Acknowledge(string target, string id) =>
        Atomic(() => new InboxRepository(Db).Acknowledge(target, id));

    internal int AcknowledgeAll(string target) =>
        Atomic(() => new InboxRepository(Db).AcknowledgeAll(target));

    internal InboxItem Preview(string id) =>
        ReadSnapshot(() => new InboxRepository(Db).Preview(id));

    internal List<HandoffRoute> RecentHandoffs() =>
        ReadSnapshot(() => new InboxRepository(Db).RecentHandoffs());

    internal List<TimelineEntry> Timeline(string topic, int recent) =>
        ReadSnapshot(() => new InboxRepository(Db).Timeline(topic, recent));

    internal InboxItem Pending(string target, string id) =>
        ReadSnapshot(() => new InboxRepository(Db).Pending(target, id));

    internal List<string> WakeTargets() =>
        ReadSnapshot(() => new InboxRepository(Db).WakeTargets());

    internal bool TakeWake(string target) =>
        Atomic(() => new InboxRepository(Db).TakeWake(target));

    internal void ClearWake(string target) =>
        Atomic(() => new InboxRepository(Db).ClearWake(target));

    internal List<InboxItem> Automatic(string? target=null) =>
        ReadSnapshot(() => new InboxRepository(Db).Automatic(target));

    internal bool OfferNativeMessage(InboxItem item, string mode) =>
        Atomic(() => new DeliveryClaimRepository(Db).OfferNativeMessage(item, mode));

    internal string? NextNativeOffer(string grant) =>
        ReadSnapshot(() => new DeliveryClaimRepository(Db).NextNativeOffer(grant));

    internal InboxDelivery? TakeNativeMessage(string grant, string? messageId, bool activePull = false, bool batch=false) =>
        Atomic(() => new DeliveryClaimRepository(Db).TakeNativeMessage(grant, messageId, activePull, batch));

    internal bool AwaitingCompatibility(string id) =>
        ReadSnapshot(() => new DeliveryBatchRepository(Db).AwaitingCompatibility(id));

    internal bool ClaimMessage(string id, bool automatic, bool immediate = false, bool pointer = false) =>
        Atomic(() => new DeliveryClaimRepository(Db).ClaimMessage(id, automatic, immediate, pointer));

    internal int ReconcileNativeClaims() =>
        Atomic(() => new DeliveryClaimRepository(Db).ReconcileNativeClaims());

    internal InboxItem WithdrawPaneMessage(string window,string id,bool edit) =>
        Atomic(() => new DeliveryClaimRepository(Db).WithdrawPaneMessage(window, id, edit));

    internal void PrioritizeNativeMessage(string grant,string id,bool automatic=false) =>
        Atomic(() => new DeliveryClaimRepository(Db).PrioritizeNativeMessage(grant, id, automatic));

    internal void ReturnSteerClaim(string grant,string id,bool manuallyOffered) =>
        Atomic(() => new DeliveryClaimRepository(Db).ReturnSteerClaim(grant, id, manuallyOffered));

    internal void UpdateDshClaim(string grant,string id,bool failed) =>
        Atomic(() => new DeliveryClaimRepository(Db).UpdateDshClaim(grant, id, failed));

    internal void FinishNativeMessage(string id, bool written) =>
        Atomic(() => new DeliveryClaimRepository(Db).FinishNativeMessage(id, written));

    internal void ConfirmNativeRead(string grant,string id,bool steered=false) =>
        Atomic(() => new DeliveryClaimRepository(Db).ConfirmNativeRead(grant, id, steered));

    internal void FinishMessage(string id, string state) =>
        Atomic(() => new DeliveryClaimRepository(Db).FinishMessage(id, state));

    internal void MarkPointerSent(string id) =>
        Atomic(() => new DeliveryClaimRepository(Db).MarkPointerSent(id));

    internal void MarkNativeQueued(string id) =>
        Atomic(() => new DeliveryClaimRepository(Db).MarkNativeQueued(id));

    internal bool ConfirmLateReceipt(string id) =>
        Atomic(() => new DeliveryClaimRepository(Db).ConfirmLateReceipt(id));

    internal bool NeedsDeliveryReview(string id) =>
        ReadSnapshot(() => new DeliveryClaimRepository(Db).NeedsDeliveryReview(id));
}
