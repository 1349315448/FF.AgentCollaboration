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

    internal void MarkHandoffRequested(string windowId) =>
        Atomic(() => new ContinuationRepository(Db).MarkHandoffRequested(windowId));

    internal void ClearHandoffRequest(string windowId) =>
        Atomic(() => new ContinuationRepository(Db).ClearHandoffRequest(windowId));

    internal bool HasPendingHandoffRequest(string windowId) =>
        Atomic(() => new ContinuationRepository(Db).HasPendingHandoffRequest(windowId));

    internal (string Status, string? Id) ScheduleSessionContinuation(string grant, decimal? usage, string? compaction,
        string? summary, string? knowledgePath, string? title = null) =>
        Atomic(() => new ContinuationRepository(Db).ScheduleSessionContinuation(grant, usage, compaction, summary, knowledgePath, title));

    internal string ScheduleManualContinuation(string windowId, string summary, string? title = null) =>
        Atomic(() => new ContinuationRepository(Db).ScheduleManualContinuation(windowId, summary, title));

    internal void RecordHandoffWarning(AgentWindow window, string message) =>
        Atomic(() => new ContinuationRepository(Db).RecordHandoffWarning(window, message));

    internal List<SessionContinuation> SessionContinuations() =>
        ReadSnapshot(() => new ContinuationRepository(Db).SessionContinuations());

    internal int UnsettledDeliveryCount(string window) =>
        ReadSnapshot(() => new ContinuationRepository(Db).UnsettledDeliveryCount(window));

    internal bool HasUnsettledDelivery(string window) =>
        ReadSnapshot(() => new ContinuationRepository(Db).HasUnsettledDelivery(window));

    internal void StartContinuation(SessionContinuation job,string next,bool force=false) =>
        Atomic(() => new ContinuationRepository(Db).StartContinuation(job, next, force));

    internal bool CancelContinuation(string windowId) =>
        Atomic(() => new ContinuationRepository(Db).CancelContinuation(windowId));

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
