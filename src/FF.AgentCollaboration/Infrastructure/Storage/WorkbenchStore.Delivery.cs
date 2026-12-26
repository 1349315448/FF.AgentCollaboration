using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed record UnreadDelivery(int Count,string OldestId,string OldestSender,string? ClaimableId);
internal sealed record DeliveryAttempt(string Id,string Target,string State,string? Offer,int Count,long AttemptedAt);

internal sealed partial class WorkbenchStore
{
    private void InitializeDelivery()
    {
        var columns=Read("PRAGMA table_info(inbox)",r=>r.GetString(1)).ToHashSet();
        if (!columns.Contains("retry_count")) Exec("ALTER TABLE inbox ADD COLUMN retry_count INTEGER NOT NULL DEFAULT 0");
        if (!columns.Contains("last_attempt_at")) Exec("ALTER TABLE inbox ADD COLUMN last_attempt_at INTEGER");
        if (!columns.Contains("stalled_reason")) Exec("ALTER TABLE inbox ADD COLUMN stalled_reason TEXT");
        if (!columns.Contains("stall_notified")) Exec("ALTER TABLE inbox ADD COLUMN stall_notified INTEGER NOT NULL DEFAULT 0");
        if (!columns.Contains("delivered_by")) Exec("ALTER TABLE inbox ADD COLUMN delivered_by TEXT");
        if (!columns.Contains("delivery_batch")) Exec("ALTER TABLE inbox ADD COLUMN delivery_batch TEXT");
        if (!Read("PRAGMA table_info(windows)",r=>r.GetString(1)).Contains("auto_batch"))
            Exec("ALTER TABLE windows ADD COLUMN auto_batch INTEGER NOT NULL DEFAULT 1");
        Exec("CREATE INDEX IF NOT EXISTS inbox_delivery_batch ON inbox(delivery_batch) WHERE delivery_batch IS NOT NULL");
        Exec("CREATE INDEX IF NOT EXISTS inbox_unread_target ON inbox(target) WHERE acknowledged=0 AND state IN ('pending','writing','delivery_uncertain')");
    }

    internal UnreadDelivery? UnreadDeliveries(string window) =>
        ReadSnapshot(() => new DeliveryAttemptRepository(Db).UnreadDeliveries(window));

    internal List<string> DueDeliveryTargets(long now,int delay,int limit) =>
        ReadSnapshot(() => new DeliveryAttemptRepository(Db).DueDeliveryTargets(now, delay, limit));

    internal DeliveryAttempt? NextDueDelivery(string target,long now,int delay,int limit,bool canRetryPointer) =>
        ReadSnapshot(() => new DeliveryAttemptRepository(Db).NextDueDelivery(target, now, delay, limit, canRetryPointer));

    internal bool RenewDelivery(DeliveryAttempt attempt,bool pointer) =>
        Atomic(() => new DeliveryAttemptRepository(Db).RenewDelivery(attempt, pointer));

    internal bool StallDelivery(DeliveryAttempt attempt,string reason) =>
        Atomic(() => new DeliveryAttemptRepository(Db).StallDelivery(attempt, reason));

    internal void RetryStalledDelivery(string target,string id) =>
        Atomic(() => new DeliveryAttemptRepository(Db).RetryStalledDelivery(target, id));
}
