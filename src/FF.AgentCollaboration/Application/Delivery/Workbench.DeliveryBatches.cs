using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Application;

internal sealed partial class Workbench
{
    internal async Task RequestDeliveryBatch(string id,CancellationToken ct)
    {
        var terminal=Terminal(id);
        using var state=new WorkbenchStore(Root);
        var window=state.Window(id);
        bool ready=window.PlatformInbox
            ? terminal.PlatformStatus?.PendingApproval==null &&
                (terminal.ProtocolActivity=="idle" || terminal.PlatformStatus?.CanSteer==true)
            : terminal.CanDeliver(true) || terminal.Enqueue!=null && terminal.CanQueueNative(false);
        if (!ready || !window.AutoReceive)
            throw new WorkbenchError("终端就绪且开启自动接收后可合并发送",WorkbenchFailure.Conflict);
        var head=state.ManualBatchHead(window);
        if (head?.Source=="peer-mailbox") await state.BeginPeerAudit(head.Id,ct);
        var offer=head==null ? ManualBatchResult.Unavailable : state.OfferManualBatch(id,head.Id);
        if (offer==ManualBatchResult.TooLarge)
            throw new WorkbenchError($"前两条可合并消息合计超过 {InboxDelivery.ByteLimit/1024} KiB，消息已保留，可逐条发送。",WorkbenchFailure.Conflict);
        if (offer!=ManualBatchResult.Offered)
            throw new WorkbenchError("当前没有两条可连续合并的消息",WorkbenchFailure.Conflict);
        events.Changed();
    }
}
