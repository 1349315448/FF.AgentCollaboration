using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed record RestartTask(string Id, string Window, string Name, string Body, bool Assigned);

internal sealed partial class WorkbenchStore
{
    private void InitializeRestartTasks() => Exec("""
        CREATE TABLE IF NOT EXISTS restart_tasks(
            id TEXT PRIMARY KEY, window_id TEXT NOT NULL, engine TEXT NOT NULL, session TEXT NOT NULL,
            body TEXT NOT NULL, operation TEXT, released INTEGER NOT NULL DEFAULT 0
        );
        CREATE UNIQUE INDEX IF NOT EXISTS restart_one_draft ON restart_tasks(window_id) WHERE operation IS NULL AND released=0;
        """);

    internal string SaveRestartTask(string grant, string body) =>
        Atomic(() => new RestartTaskRepository(Db).SaveRestartTask(grant, body));

    internal List<RestartTask> PendingRestartTasks() =>
        ReadSnapshot(() => new RestartTaskRepository(Db).PendingRestartTasks());

    internal void BindRestartTasks(string operation, string[] selected) =>
        Atomic(() => new RestartTaskRepository(Db).BindRestartTasks(operation, selected));

    internal string[] StartupWindows(string? operation) =>
        ReadSnapshot(() => new RestartTaskRepository(Db).StartupWindows(operation));

    internal void ReleaseRestartTasks(string operation, string window) =>
        Atomic(() => new RestartTaskRepository(Db).ReleaseRestartTasks(operation, window));
}
