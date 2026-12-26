using System.Globalization;
using FF.AgentCollaboration.Domain;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class IdleSleepRepository(StoreSession db)
{
    private const string IdleSleepEligible = """
        w.online=1 AND w.closed=0 AND w.grant_hash IS NOT NULL
        AND EXISTS(SELECT 1 FROM topics t WHERE t.id=w.topic_id AND t.status='active' AND t.deleted_at IS NULL)
        AND NOT EXISTS(SELECT 1 FROM inbox i WHERE i.target=w.id AND i.acknowledged=0
            AND i.state IN ('pending','writing','delivery_uncertain'))
        AND NOT EXISTS(SELECT 1 FROM inbox i WHERE i.target=w.id AND i.acknowledged=0
            AND i.work_state IN ('working','replying','need_info'))
        AND NOT EXISTS(SELECT 1 FROM agent_interrupt a JOIN inbox i ON i.id=a.task
            WHERE a.retry_due IS NOT NULL AND i.target=w.id AND i.acknowledged=0)
        AND NOT EXISTS(SELECT 1 FROM user_confirmations c WHERE c.requester=w.id AND c.status IN ('pending','running'))
        AND NOT EXISTS(SELECT 1 FROM session_continuation j WHERE j.window_id=w.id AND j.stage IN ('queued','starting','handoff'))
        AND NOT EXISTS(SELECT 1 FROM restart_tasks r WHERE r.window_id=w.id AND r.released=0 AND r.operation IS NOT NULL)
        """;

    internal int IdleSleepMinutes() =>
        int.TryParse(new SettingRepository(db).Setting("idle_sleep_minutes"), NumberStyles.None, CultureInfo.InvariantCulture, out int minutes) &&
            IdleSleepPreference.IsValid(minutes) ? minutes : IdleSleepPreference.DefaultMinutes;

    internal int SaveIdleSleep(IdleSleepPreference preference)
    {
        int minutes = preference.Validate();
        db.Exec("INSERT INTO settings VALUES('idle_sleep_minutes',$p0) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
            minutes.ToString(CultureInfo.InvariantCulture));
        return minutes;
    }

    internal List<string> IdleSleepCandidates() => db.Read($"SELECT w.id FROM windows w WHERE {IdleSleepEligible}", row => row.GetString(0));

    internal bool IsAutoSleeping(string id) =>
        db.Read("SELECT idle_sleeping FROM windows WHERE id=$p0", row => row.GetBoolean(0), id).SingleOrDefault();

    internal bool TrySuspendIdleWindow(string id, string grantHash, int expectedMinutes, Func<bool> reserve)
    {
        if (IdleSleepMinutes() != expectedMinutes || db.Read($"""
            SELECT 1 FROM windows w WHERE w.id=$p0 AND w.grant_hash=$p1 AND {IdleSleepEligible}
            """, _ => true, id, grantHash).Count == 0 || !reserve()) return false;
        // Preserve wake requests and the session binding. New messages will see a normal offline window.
        db.Exec("UPDATE windows SET grant_hash=NULL,online=0,idle_sleeping=1 WHERE id=$p0", id);
        return true;
    }
}
