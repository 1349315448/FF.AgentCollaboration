using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed record SessionContinuation(string Id,string Window,string Engine,string OldSession,string? OldTitle,
    string Title,string Summary,string? KnowledgePath,string? NewSession,string Stage,long? StartedAt);

internal sealed partial class WorkbenchStore
{
    private void InitializeSessionContinuation() => Exec("""
        CREATE TABLE IF NOT EXISTS session_continuation(
            id TEXT PRIMARY KEY, window_id TEXT NOT NULL, engine TEXT NOT NULL, old_session TEXT NOT NULL,
            old_title TEXT, title TEXT NOT NULL, summary TEXT NOT NULL, knowledge_path TEXT, new_session TEXT,
            stage TEXT NOT NULL DEFAULT 'queued', started_at INTEGER
        );
        CREATE UNIQUE INDEX IF NOT EXISTS session_continuation_active ON session_continuation(window_id)
            WHERE stage IN ('queued','starting','handoff');
        """);

    internal string ScheduleSessionContinuation(string grant,string summary,string? knowledgePath) =>
        Atomic(() => new ContinuationRepository(Db).ScheduleSessionContinuation(grant, summary, knowledgePath));

    internal List<SessionContinuation> SessionContinuations() =>
        ReadSnapshot(() => new ContinuationRepository(Db).SessionContinuations());

    internal bool HasUnsettledDelivery(string window) =>
        ReadSnapshot(() => new ContinuationRepository(Db).HasUnsettledDelivery(window));

    internal void StartContinuation(SessionContinuation job,string next) =>
        Atomic(() => new ContinuationRepository(Db).StartContinuation(job, next));

    internal bool IsContinuationHandoff(string id) =>
        ReadSnapshot(() => new ContinuationRepository(Db).IsContinuationHandoff(id));

    internal void ResetContinuation(SessionContinuation job) =>
        Atomic(() => new ContinuationRepository(Db).ResetContinuation(job));

    internal void ReleaseContinuation(SessionContinuation job,AgentWindow window) =>
        Atomic(() => new ContinuationRepository(Db).ReleaseContinuation(job, window));

    internal string? ContinuationDelivery(SessionContinuation job) =>
        ReadSnapshot(() => new ContinuationRepository(Db).ContinuationDelivery(job));

    internal void FinishContinuation(SessionContinuation job,bool complete) =>
        Atomic(() => new ContinuationRepository(Db).FinishContinuation(job, complete));
}
