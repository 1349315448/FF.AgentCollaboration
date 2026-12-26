using System.Text.Json;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    // No replay payload on disk. A crashed process cannot turn an uncertain result into another invocation.
    private void InitializeActionPlans() => Exec("""
        CREATE TABLE IF NOT EXISTS action_runs(
            request TEXT PRIMARY KEY, digest TEXT NOT NULL, card TEXT, status TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS action_targets(
            id TEXT PRIMARY KEY, project TEXT, window_id TEXT, plugin TEXT, profile TEXT,
            server TEXT, tool TEXT, scope TEXT UNIQUE, description TEXT, revision TEXT);
        CREATE TRIGGER IF NOT EXISTS forget_action_targets AFTER DELETE ON managed_plugins BEGIN
            DELETE FROM action_targets WHERE plugin=OLD.id;
        END;
        CREATE TRIGGER IF NOT EXISTS revoke_action_targets AFTER UPDATE OF access ON secret_permissions WHEN NEW.access=0 BEGIN
            DELETE FROM action_targets WHERE window_id=NEW.window_id;
        END;
        """);

    internal sealed record ActionRun(string Digest,string? Card,string Status);

    internal ActionRun? FindAction(string request) =>
        ReadSnapshot(() => new ActionPlanRepository(Db).FindAction(request));

    internal string? StartAction(string grant,string request,string digest,UserConfirmationRequest approval,bool automatic) =>
        Atomic(() => new ActionPlanRepository(Db).StartAction(grant, request, digest, approval, automatic));

    internal UserConfirmation FlowCard(string topic,string id) =>
        ReadSnapshot(() => new ActionPlanRepository(Db).FlowCard(topic, id));

    internal void ActionProgress(string id,UserConfirmationResult result) =>
        Atomic(() => new ActionPlanRepository(Db).ActionProgress(id, result));

    internal string? TargetGrant(string scope) =>
        ReadSnapshot(() => new ActionPlanRepository(Db).TargetGrant(scope));

    internal void SaveTarget(string project,string window,string plugin,string profile,string server,
        string tool,string scope,string description,string revision) =>
        Atomic(() => new ActionPlanRepository(Db).SaveTarget(project, window, plugin, profile, server, tool, scope, description, revision));

    internal void RemoveTargets(string project,string window,string plugin,string profile,string server,string tool) =>
        Atomic(() => new ActionPlanRepository(Db).RemoveTargets(project, window, plugin, profile, server, tool));

    internal IEnumerable<ToolGrant> TargetGrants() =>
        ReadSnapshot(() => new ActionPlanRepository(Db).TargetGrants());
}
