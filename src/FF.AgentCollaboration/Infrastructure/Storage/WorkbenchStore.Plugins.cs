using System.Text.Json;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializePlugins() => Exec("""
        CREATE TABLE IF NOT EXISTS managed_plugins(
            id TEXT PRIMARY KEY, revision TEXT NOT NULL, manifest TEXT NOT NULL,
            package TEXT NOT NULL, sha256 TEXT NOT NULL, bindings TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS plugin_tool_grants(
            id TEXT PRIMARY KEY, project TEXT NOT NULL, window_id TEXT NOT NULL,
            plugin TEXT NOT NULL, server TEXT NOT NULL, tool TEXT NOT NULL, scope_hash TEXT NOT NULL,
            UNIQUE(project,window_id,plugin,server,tool));
        CREATE TRIGGER IF NOT EXISTS forget_plugin_tools AFTER DELETE ON managed_plugins
            BEGIN DELETE FROM plugin_tool_grants WHERE plugin=OLD.id; END;
        CREATE TRIGGER IF NOT EXISTS forget_window_tools AFTER UPDATE OF access ON secret_permissions WHEN NEW.access=0
            BEGIN DELETE FROM plugin_tool_grants WHERE window_id=NEW.window_id; END;
        CREATE TABLE IF NOT EXISTS plugin_operation_switch(
            project TEXT,plugin TEXT,enabled INTEGER NOT NULL,PRIMARY KEY(project,plugin));
        CREATE TABLE IF NOT EXISTS plugin_operations(
            id TEXT PRIMARY KEY,project TEXT,window_id TEXT,plugin TEXT,server TEXT,tool TEXT,scope_hash TEXT UNIQUE,profile TEXT,
            UNIQUE(project,window_id,plugin,profile,server,tool));
        CREATE TRIGGER IF NOT EXISTS remove_plugin_operations AFTER DELETE ON managed_plugins BEGIN
            DELETE FROM plugin_operations WHERE plugin=OLD.id;
            DELETE FROM plugin_operation_switch WHERE plugin=OLD.id;
        END;
        CREATE TRIGGER IF NOT EXISTS remove_window_operations AFTER UPDATE OF access ON secret_permissions WHEN NEW.access=0
            BEGIN DELETE FROM plugin_operations WHERE window_id=NEW.window_id; END;
        CREATE TABLE IF NOT EXISTS plugin_tool_descriptions(scope_hash TEXT PRIMARY KEY,description TEXT NOT NULL);
        CREATE TRIGGER IF NOT EXISTS clear_old_description AFTER DELETE ON plugin_tool_grants
            BEGIN DELETE FROM plugin_tool_descriptions WHERE scope_hash=OLD.scope_hash; END;
        CREATE TRIGGER IF NOT EXISTS clear_tool_description AFTER DELETE ON plugin_operations
            BEGIN DELETE FROM plugin_tool_descriptions WHERE scope_hash=OLD.scope_hash; END;
        CREATE TABLE IF NOT EXISTS plugin_access_epochs(window_id TEXT PRIMARY KEY, revision TEXT NOT NULL);
        CREATE TRIGGER IF NOT EXISTS revoke_plugin_previews AFTER UPDATE OF access ON secret_permissions
            WHEN OLD.access=1 AND NEW.access=0 BEGIN
                INSERT OR REPLACE INTO plugin_access_epochs VALUES(NEW.window_id,hex(randomblob(16)));
            END;
        """);

    internal string? SecretAccessRevision(string id) =>
        ReadSnapshot(() => new PluginRepository(Db).SecretAccessRevision(id));

    internal sealed record ToolGrant(string Id,string Project,string WindowId,string WindowName,string PluginId,
        string Server,string Tool,[property:System.Text.Json.Serialization.JsonIgnore] string ScopeHash,string Profile,bool Enabled,string? Description,
        [property:System.Text.Json.Serialization.JsonIgnore] string? TargetRevision=null);

    internal void SaveToolDescription(string scope,string text) =>
        Atomic(() => new PluginGrantRepository(Db).SaveToolDescription(scope, text));

    internal bool OperationsEnabled(string project,string plugin) =>
        ReadSnapshot(() => new PluginGrantRepository(Db).OperationsEnabled(project, plugin));

    internal void SetOperations(string project,string plugin,bool enabled) =>
        Atomic(() => new PluginGrantRepository(Db).SetOperations(project, plugin, enabled));

    internal ToolGrant[] ToolGrants() =>
        ReadSnapshot(() => new PluginGrantRepository(Db).ToolGrants());

    internal string? GrantedTool(string hash) =>
        ReadSnapshot(() => new PluginGrantRepository(Db).GrantedTool(hash));

    internal void RememberTool(string project,string window,string plugin,string profile,string server,string tool,string hash) =>
        Atomic(() => new PluginGrantRepository(Db).RememberTool(project, window, plugin, profile, server, tool, hash));

    internal void ForgetTool(string id) =>
        Atomic(() => new PluginGrantRepository(Db).ForgetTool(id));

    internal ManagedPlugin[] InstalledPlugins() =>
        ReadSnapshot(() => new PluginRepository(Db).InstalledPlugins());

    internal ManagedPlugin? FindPlugin(string id) =>
        ReadSnapshot(() => new PluginRepository(Db).FindPlugin(id));

    internal void ChangePlugin(Action change) => Atomic(change);

    internal void SavePluginCore(ManagedPlugin plugin,string? previousRevision,
        IReadOnlyList<(ManagedSkill Skill,Dictionary<string,byte[]> Files)> skills) =>
        Atomic(() => new PluginRepository(Db).SavePluginCore(plugin, previousRevision, skills));

    internal void DeletePluginCore(string id,string revision) =>
        Atomic(() => new PluginRepository(Db).DeletePluginCore(id, revision));
}
