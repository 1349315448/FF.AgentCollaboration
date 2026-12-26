using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    // Keep only routing metadata. Pending cards use their authoritative status, not this event history.
    private void InitializeAlerts() => Exec("""
        CREATE TABLE IF NOT EXISTS workbench_alert(
            id TEXT PRIMARY KEY, post TEXT NOT NULL, kind TEXT NOT NULL, sender TEXT NOT NULL,
            created_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now'))
        );
        CREATE INDEX IF NOT EXISTS workbench_alert_post ON workbench_alert(post);
        CREATE INDEX IF NOT EXISTS alert_interrupts ON workbench_alert(created_at DESC) WHERE kind='interrupt';
        CREATE TRIGGER IF NOT EXISTS workbench_alert_cleanup AFTER DELETE ON chat_post
        BEGIN DELETE FROM workbench_alert WHERE post=OLD.id; END;
        """);

    internal List<WorkbenchAlert> WorkbenchAlerts() =>
        ReadSnapshot(() => new AlertRepository(Db).WorkbenchAlerts());
}
