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

    internal string? SecretAccessRevision(string id) => Read(
        "SELECT revision FROM plugin_access_epochs WHERE window_id=$p0",row=>row.GetString(0),id).SingleOrDefault();

    internal sealed record ToolGrant(string Id,string Project,string WindowId,string WindowName,string PluginId,
        string Server,string Tool,[property:System.Text.Json.Serialization.JsonIgnore] string ScopeHash,string Profile,bool Enabled,string? Description,
        [property:System.Text.Json.Serialization.JsonIgnore] string? TargetRevision=null);

    internal void SaveToolDescription(string scope,string text) =>
        Exec("INSERT OR REPLACE INTO plugin_tool_descriptions VALUES($p0,$p1)",scope,text);

    internal bool OperationsEnabled(string project,string plugin) => Read(
        "SELECT enabled FROM plugin_operation_switch WHERE project=$p0 AND plugin=$p1",r=>r.GetBoolean(0),project,plugin)
        .DefaultIfEmpty(true).Single();

    internal void SetOperations(string project,string plugin,bool enabled) =>
        Exec("INSERT OR REPLACE INTO plugin_operation_switch VALUES($p0,$p1,$p2)",project,plugin,enabled?1:0);

    // Old grants stay scoped to their original window.
    private const string AllGrants="WITH grants AS (SELECT *,'' AS profile FROM plugin_tool_grants UNION ALL SELECT * FROM plugin_operations) ";


    internal ToolGrant[] ToolGrants() => Read(AllGrants+"""
        SELECT g.id,g.project,g.window_id,w.name,g.plugin,g.server,g.tool,g.scope_hash,g.profile,coalesce(s.enabled,1),d.description
        FROM grants g LEFT JOIN plugin_tool_descriptions d ON d.scope_hash=g.scope_hash JOIN windows w ON w.id=g.window_id LEFT JOIN plugin_operation_switch s
        ON s.project=g.project AND s.plugin=g.plugin WHERE w.closed=0 ORDER BY g.id
        """,r=>new ToolGrant(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),
            r.GetString(4),r.GetString(5),r.GetString(6),r.GetString(7),r.GetString(8),r.GetBoolean(9),Optional(r,10))).ToArray();

    internal string? GrantedTool(string hash) => Read(AllGrants+"""
        SELECT g.id FROM grants g LEFT JOIN plugin_operation_switch s ON s.project=g.project AND s.plugin=g.plugin
        WHERE g.scope_hash=$p0 AND coalesce(s.enabled,1)=1
        """,r=>r.GetString(0),hash).SingleOrDefault();

    internal void RememberTool(string project,string window,string plugin,string profile,string server,string tool,string hash)
    {
        if(profile=="") Exec("DELETE FROM plugin_tool_grants WHERE project=$p0 AND window_id=$p1 AND plugin=$p2 AND server=$p3 AND tool=$p4",
            project,window,plugin,server,tool);
        Exec("INSERT OR REPLACE INTO plugin_operations VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7)",
            Guid.NewGuid().ToString("N"),project,window,plugin,server,tool,hash,profile);
    }

    internal void ForgetTool(string id)
    {
        Exec("DELETE FROM action_targets WHERE id=$p0",id);
        Exec("DELETE FROM plugin_tool_grants WHERE id=$p0",id);
        Exec("DELETE FROM plugin_operations WHERE id=$p0",id);
    }

    private const string PluginColumns="revision,manifest,package,sha256,bindings";

    private static ManagedPlugin ReadPlugin(Microsoft.Data.Sqlite.SqliteDataReader row) => new(
        JsonSerializer.Deserialize<PluginManifest>(row.GetString(1))!,row.GetString(0),row.GetString(2),
        row.GetString(3),JsonSerializer.Deserialize<PluginBinding[]>(row.GetString(4))!);

    internal ManagedPlugin[] InstalledPlugins() => Read($"SELECT {PluginColumns} FROM managed_plugins ORDER BY id",ReadPlugin).ToArray();

    internal ManagedPlugin? FindPlugin(string id) =>
        Read($"SELECT {PluginColumns} FROM managed_plugins WHERE id=$p0",ReadPlugin,id).SingleOrDefault();

    internal void ChangePlugin(Action change) => Atomic(change);

    internal void SavePluginCore(ManagedPlugin plugin,string? previousRevision,
        IReadOnlyList<(ManagedSkill Skill,Dictionary<string,byte[]> Files)> skills)
    {
        string id=plugin.Manifest.Id;
        if(FindPlugin(id)?.Revision!=previousRevision) throw PluginChanged();
        Exec("""
            INSERT INTO managed_plugins VALUES($p0,$p1,$p2,$p3,$p4,$p5)
            ON CONFLICT(id) DO UPDATE SET revision=excluded.revision,manifest=excluded.manifest,
                package=excluded.package,sha256=excluded.sha256,bindings=excluded.bindings
            """,id,plugin.Revision,JsonSerializer.Serialize(plugin.Manifest),plugin.Package,
            plugin.Sha256,JsonSerializer.Serialize(plugin.Bindings));
        var previous=Skills().Where(s=>s.PluginId==id).ToDictionary(s=>s.Name,StringComparer.OrdinalIgnoreCase);
        foreach(var (skill,files) in skills)
        {
            previous.Remove(skill.Name,out var prior);
            SaveSkillCore(prior==null?skill:skill with {Id=prior.Id},files,prior?.Revision);
        }
        foreach(var skill in previous.Values) RetireSkill(skill.Id,skill.Revision);
    }

    internal void DeletePluginCore(string id,string revision)
    {
        if(Exec("DELETE FROM managed_plugins WHERE id=$p0 AND revision=$p1",id,revision)!=1) throw PluginChanged();
        foreach(var skill in Skills().Where(s=>s.PluginId==id)) RetireSkill(skill.Id,skill.Revision);
    }

    private static WorkbenchError PluginChanged() => new("插件已变更，请重新打开配置",WorkbenchFailure.Conflict);
}
