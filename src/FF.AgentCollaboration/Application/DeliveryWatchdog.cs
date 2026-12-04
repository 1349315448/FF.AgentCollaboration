using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Infrastructure.Terminal;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace FF.AgentCollaboration.Application;

internal sealed record DeliveryReadiness(bool NativeInbox,bool CanRetryPointer)
{
    internal static DeliveryReadiness? From(TerminalSession? terminal) =>
        terminal is {Online:true} && terminal.ViewState().Activity=="idle" && terminal.PlatformStatus?.PendingApproval==null
        ? new(terminal.NativeInbox,terminal.ControlName!=null || terminal.Enqueue!=null || terminal.CanDeliver(true)) : null;
}

internal sealed class DeliveryWatchdog(WorkbenchEvents events,ILogger logger)
{
    private const int Limit=3;
    private readonly int seconds=int.TryParse(Environment.GetEnvironmentVariable("FF_DELIVERY_RETRY_SECONDS"),out int delay)
        ? Math.Clamp(delay,1,45) : 45;

    internal void Tick(WorkbenchStore state,Func<string,DeliveryReadiness?> readiness,IReadOnlyDictionary<string,Task> active)
    {
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        // 按收件窗口分配补推机会，忙窗口的积压不会挡住其他窗口。
        foreach (string id in state.DueDeliveryTargets(now,seconds,Limit))
        {
            if (active.ContainsKey(id) || readiness(id) is not { } target ||
                state.NextDueDelivery(id,now,seconds,Limit,target.CanRetryPointer) is not { } item) continue;

            bool pointer=item.Offer=="pty-pointer";
            bool offered=item.State=="pending" && target.NativeInbox;
            if ((pointer || offered) && item.Count<Limit)
            {
                // 只重复通知，同一个消息 ID 的正文仍由工作台事务认领一次。
                if (!state.RenewDelivery(item,pointer)) continue;
                logger.LogInformation("Retried inbox notification {Message}, attempt {Attempt}/{Limit}",item.Id,item.Count+1,Limit);
            }
            else
            {
                // 写入正文或认领后可能已经执行。保留晚回执核对，由用户决定是否重推。
                string reason=item.Count>=Limit ? "retry-limit" : "receipt-unconfirmed";
                if (!state.StallDelivery(item,reason)) continue;
                logger.LogWarning("Inbox delivery {Message} parked: {Reason}",item.Id,reason);
            }
            events.Changed();
        }
    }

    internal async Task ReviewReceipts(string root,Func<IEnumerable<TerminalSession>> terminals,CancellationToken ct)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(5));
        using var state=new WorkbenchStore(root);
        while (await timer.WaitForNextTickAsync(ct))
            foreach (var terminal in terminals())
                try
                {
                    foreach (string message in await terminal.ReconcileReceipts(state.NeedsDeliveryReview,ct))
                    {
                        if (state.ConfirmLateReceipt(message)) events.RefreshPages();
                        terminal.RemoveReceipt(message);
                    }
                }
                catch (Exception error) when (error is IOException or ObjectDisposedException or SqliteException)
                { logger.LogDebug("Delivery review deferred: {Type}",error.GetType().Name); }
    }
}
