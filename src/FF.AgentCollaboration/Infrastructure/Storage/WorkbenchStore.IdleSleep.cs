using System.Globalization;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializeIdleSleep(List<string> windowColumns)
    {
        if (!windowColumns.Contains("idle_sleeping"))
            Exec("ALTER TABLE windows ADD COLUMN idle_sleeping INTEGER NOT NULL DEFAULT 0");
        Exec("""
            CREATE INDEX IF NOT EXISTS inbox_open_work_target ON inbox(target)
            WHERE acknowledged=0 AND work_state IN ('working','replying','need_info');
            CREATE INDEX IF NOT EXISTS pending_confirmation_requester ON user_confirmations(requester)
            WHERE status IN ('pending','running');
            """);
    }

    internal int IdleSleepMinutes() =>
        ReadSnapshot(() => new IdleSleepRepository(Db).IdleSleepMinutes());

    internal int SaveIdleSleep(IdleSleepPreference preference) =>
        Atomic(() => new IdleSleepRepository(Db).SaveIdleSleep(preference));

    internal List<string> IdleSleepCandidates() =>
        ReadSnapshot(() => new IdleSleepRepository(Db).IdleSleepCandidates());

    internal bool TrySuspendIdleWindow(string id, string grantHash, int expectedMinutes, Func<bool> reserve) =>
        Atomic(() => new IdleSleepRepository(Db).TrySuspendIdleWindow(id, grantHash, expectedMinutes, reserve));
}
