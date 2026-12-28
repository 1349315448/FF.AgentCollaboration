namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializeEmailWindows() => Exec("""
        CREATE TABLE IF NOT EXISTS email_windows(
            topic TEXT NOT NULL, kind TEXT NOT NULL, dedupe TEXT, sent_at INTEGER NOT NULL,
            PRIMARY KEY(topic,kind)
        );
        """);

    internal void VerifyEmailTaskBinding(string topic, string kind, string? taskId, string? dedupeKey) =>
        ReadSnapshot(() => { new NotificationRepository(Db).VerifyEmailTaskBinding(topic, kind, taskId, dedupeKey); return true; });

    internal bool ClaimEmailWindow(string topic, string kind, string? dedupe) =>
        Atomic(() => new NotificationRepository(Db).ClaimEmailWindow(topic, kind, dedupe));

    internal void ReleaseEmailWindow(string topic, string kind) =>
        Atomic(() => new NotificationRepository(Db).ReleaseEmailWindow(topic, kind));
}
