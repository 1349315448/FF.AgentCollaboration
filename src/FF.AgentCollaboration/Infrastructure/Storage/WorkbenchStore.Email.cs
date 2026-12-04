namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializeEmailWindows() => Exec("""
        CREATE TABLE IF NOT EXISTS email_windows(
            topic TEXT NOT NULL, kind TEXT NOT NULL, dedupe TEXT, sent_at INTEGER NOT NULL,
            PRIMARY KEY(topic,kind)
        );
        """);

    internal bool ClaimEmailWindow(string topic, string kind, string? dedupe)
    {
        bool allowed = false;
        Atomic(() =>
        {
            Exec("DELETE FROM email_windows WHERE sent_at<=unixepoch()-60");
            allowed = Exec("""
                INSERT OR IGNORE INTO email_windows(topic,kind,dedupe,sent_at)
                SELECT $p0,$p1,$p2,unixepoch()
                WHERE $p2 IS NULL OR NOT EXISTS(SELECT 1 FROM email_windows WHERE topic=$p0 AND dedupe=$p2)
                """,topic,kind,dedupe) != 0;
        });
        return allowed;
    }

    internal void ReleaseEmailWindow(string topic, string kind) =>
        Exec("DELETE FROM email_windows WHERE topic=$p0 AND kind=$p1",topic,kind);
}
