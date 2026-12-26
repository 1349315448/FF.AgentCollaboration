using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Infrastructure.Terminal;

namespace FF.AgentCollaboration.Application;

internal sealed class DeliveryBatcher(WorkbenchEvents events)
{
    internal async Task<bool> NotifyPty(WorkbenchStore state,AgentWindow window,TerminalSession terminal,InboxItem head,
        bool immediate,CancellationToken ct,bool nativeQueue=false)
    {
        if (window.PlatformInbox || !nativeQueue && !terminal.CanDeliver(true,immediate)) return false;
        var delivery=state.PreviewPtyBatch(window,head);
        if (!delivery.IsBatch) return false;

        // The combined envelope is multiline and exceeds the single-line compatibility buffer.
        // The terminal receives one short pointer. All bodies remain in the durable inbox.
        foreach(var item in delivery.Items.Where(item=>item.Source=="peer-mailbox")) await state.BeginPeerAudit(item.Id,ct);
        bool claimed=false;
        bool Claim()
        {
            claimed=state.ClaimPtyBatch(delivery,immediate:immediate);
            if (claimed)
            {
                terminal.NoteReading();
                events.RefreshPages();
            }
            return claimed;
        }
        try
        {
            if (!nativeQueue)
                return await terminal.Deliver(head,true,Claim,ct,immediate,pointer:true,payload:delivery.Pointer) || claimed;
            if (!Claim()) return false;
            await terminal.EnqueueWithReceipt(head,ct,delivery.Pointer);
            return true;
        }
        catch (NativeQueueAcceptedException) when (claimed) { return true; }
        finally
        {
            if (claimed)
            {
                state.MarkPointerSent(delivery.Id);
                events.Changed();
            }
        }
    }
}
