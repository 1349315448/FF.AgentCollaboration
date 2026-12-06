using System.Text.Json;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializePlugins() => Exec("""
        CREATE TABLE IF NOT EXISTS managed_plugins(
            id TEXT PRIMARY KEY, revision TEXT NOT NULL, manifest TEXT NOT NULL,
            package TEXT NOT NULL, sha256 TEXT NOT NULL, bindings TEXT NOT NULL);
        """);

    private const string PluginColumns="revision,manifest,package,sha256,bindings";

    private static ManagedPlugin ReadPlugin(Microsoft.Data.Sqlite.SqliteDataReader row) => new(
        JsonSerializer.Deserialize<PluginManifest>(row.GetString(1))!,row.GetString(0),row.GetString(2),
        row.GetString(3),JsonSerializer.Deserialize<PluginBinding[]>(row.GetString(4))!);

    internal ManagedPlugin[] InstalledPlugins() => Read($"SELECT {PluginColumns} FROM managed_plugins ORDER BY id",ReadPlugin).ToArray();

    internal ManagedPlugin? FindPlugin(string id) =>
        Read($"SELECT {PluginColumns} FROM managed_plugins WHERE id=$p0",ReadPlugin,id).SingleOrDefault();

    internal void ChangePlugin(Action change) => Atomic(change);

    internal void SavePluginCore(ManagedPlugin plugin,string? previousRevision,
        IReadOnlyList<(ManagedSkill Skill,Dictionary<string,byte[]> Files)> skills,string[] affected)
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
        foreach(string window in affected) MarkSecretMcpChange(window);
    }

    internal void DeletePluginCore(string id,string revision,string[] affected)
    {
        if(Exec("DELETE FROM managed_plugins WHERE id=$p0 AND revision=$p1",id,revision)!=1) throw PluginChanged();
        foreach(var skill in Skills().Where(s=>s.PluginId==id)) RetireSkill(skill.Id,skill.Revision);
        foreach(string window in affected) MarkSecretMcpChange(window);
    }

    private static WorkbenchError PluginChanged() => new("插件已变更，请重新打开配置",WorkbenchFailure.Conflict);
}
