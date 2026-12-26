using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class NotificationRepository(StoreSession db)
{
    internal bool ClaimEmailWindow(string topic, string kind, string? dedupe)
    {
        db.Exec("DELETE FROM email_windows WHERE sent_at<=unixepoch()-60");
        return db.Exec("""
            INSERT OR IGNORE INTO email_windows(topic,kind,dedupe,sent_at)
            SELECT $p0,$p1,$p2,unixepoch()
            WHERE $p2 IS NULL OR NOT EXISTS(SELECT 1 FROM email_windows WHERE topic=$p0 AND dedupe=$p2)
            """,topic,kind,dedupe) != 0;
    }

    internal void ReleaseEmailWindow(string topic, string kind) =>
        db.Exec("DELETE FROM email_windows WHERE topic=$p0 AND kind=$p1",topic,kind);
}
