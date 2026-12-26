using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed record InterruptRecovery(string GrantHash,long RetryAt);
internal sealed record InterruptRetry(string Task,string Window,string? GrantHash,long Due);

internal sealed partial class WorkbenchStore
{
    private void InitializeInterrupts()
    {
        if (!Read("PRAGMA table_info(inbox)",row=>row.GetString(1)).Contains("delivered_run"))
            Exec("ALTER TABLE inbox ADD COLUMN delivered_run TEXT");
        if (!Read("PRAGMA table_info(windows)",row=>row.GetString(1)).Contains("interrupt_takeover_at"))
            Exec("ALTER TABLE windows ADD COLUMN interrupt_takeover_at INTEGER NOT NULL DEFAULT 0");
        Exec("""
            CREATE TABLE IF NOT EXISTS agent_interrupt(
                task TEXT PRIMARY KEY REFERENCES inbox(id) ON DELETE CASCADE,
                last_reply INTEGER, alerted INTEGER NOT NULL DEFAULT 0,
                auto_retried INTEGER NOT NULL DEFAULT 0, retry_due INTEGER, retry_run TEXT, retry_message TEXT
            );
            """);
        var columns=Read("PRAGMA table_info(agent_interrupt)",row=>row.GetString(1));
        if (!columns.Contains("auto_retried")) Exec("ALTER TABLE agent_interrupt ADD COLUMN auto_retried INTEGER NOT NULL DEFAULT 0");
        if (!columns.Contains("retry_due")) Exec("ALTER TABLE agent_interrupt ADD COLUMN retry_due INTEGER");
        if (!columns.Contains("retry_run")) Exec("ALTER TABLE agent_interrupt ADD COLUMN retry_run TEXT");
        if (!columns.Contains("retry_message")) Exec("ALTER TABLE agent_interrupt ADD COLUMN retry_message TEXT");
        Exec("""
            CREATE INDEX IF NOT EXISTS agent_interrupt_due ON agent_interrupt(retry_due) WHERE retry_due IS NOT NULL;
            CREATE UNIQUE INDEX IF NOT EXISTS agent_interrupt_message ON agent_interrupt(retry_message) WHERE retry_message IS NOT NULL;
            """);
        // An interrupted host cannot resume a previous terminal generation.
        CancelInterruptRetries();
    }

    internal bool AutoRetryFailedTurn() =>
        ReadSnapshot(() => new InterruptRepository(Db).AutoRetryFailedTurn());

    internal void SetAutoRetryFailedTurn(bool enabled) =>
        Atomic(() => new InterruptRepository(Db).SetAutoRetryFailedTurn(enabled));

    internal void TakeOverInterrupt(string window,string? grantHash)
    {
        if (grantHash==null) return;
        Atomic(() =>
        {
            if (InterruptRun(window,grantHash)==null)
                throw new WorkbenchError("当前平台终端已切换，请刷新后重试",WorkbenchFailure.Conflict);
            MarkInterruptTakeover(window);
        });
    }

    private void MarkInterruptTakeover(string window) =>
        Atomic(() => new InterruptRepository(Db).MarkInterruptTakeover(window));

    private void CancelInterruptRetries(string? window=null) =>
        Atomic(() => new InterruptRepository(Db).CancelInterruptRetries(window));

    private string? InterruptRun(string window,string grantHash) =>
        ReadSnapshot(() => new InterruptRepository(Db).InterruptRun(window, grantHash));

    internal (string Topic,string Post,string Notice)? RecordInterrupt(string windowId,string reason,string summary,
        string? run,long? startedAt,string? reference,InterruptRecovery? recovery) =>
        Atomic(() => new InterruptRepository(Db).RecordInterrupt(windowId, reason, summary, run, startedAt, reference, recovery));

    internal List<InterruptRetry> DueInterruptRetries(long now) =>
        ReadSnapshot(() => new InterruptRepository(Db).DueInterruptRetries(now));

    internal bool DispatchInterruptRetry(InterruptRetry retry,bool idle) =>
        Atomic(() => new InterruptRepository(Db).DispatchInterruptRetry(retry, idle));

    internal bool KeepClaimedInterruptRetry(string id) =>
        Atomic(() => new InterruptRepository(Db).KeepClaimedInterruptRetry(id));
}
