using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Engines;
using FF.AgentCollaboration.Infrastructure.Terminal;
using Microsoft.Extensions.Logging;

namespace FF.AgentCollaboration.Application;

internal sealed class DeliveryPolicy(WorkbenchEvents events, ILogger logger)
{
    internal static string? BusyAction(AgentWindow recipient, InboxItem item, PlatformTerminalStatus? status)
    {
        if (item.Source==InboxItem.InterruptRetrySource || (!recipient.AutoReceive && !item.IsPaneInput) ||
            item.NativeOffer is "deferred" or "deferred-automatic" or "priority" ||
            status is not { PendingApproval:null }) return null;
        if (status.CanSteer) return "steer";
        if (item.NativeOffer=="batch-manual") return null;

        // Codex 风格驱动要等 turn/start 返回轮次 ID 后才能追加。
        return recipient.SupportsImmediateReceive && recipient.ReceiveMode=="immediate" &&
            recipient.Engine is not ("codex" or "traecli") ? "interrupt-send" : null;
    }

    internal async Task AppendWhileBusy(AgentWindow recipient, TerminalSession terminal, InboxItem item, CancellationToken ct)
    {
        if (terminal.ControlName is not { } control || terminal.ProtocolActivity!="working") return;
        string? action=BusyAction(recipient,item,terminal.PlatformStatus);
        if (action==null) return;
        try { await PlatformTerminalControl.Send(control,new(action,Id:item.Id,Automatic:true),ct); events.Changed(); }
        catch (WorkbenchError error) when (error.Failure is WorkbenchFailure.Conflict or WorkbenchFailure.Unavailable)
        { logger.LogDebug("Busy delivery was deferred for {Message}: {Reason}",item.Id,error.Message); }
    }
}
