using System.Text.Json;
using FF.AgentCollaboration.Domain;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class PluginRepository(StoreSession db)
{
    internal string? SecretAccessRevision(string id) => db.Read(
        "SELECT revision FROM plugin_access_epochs WHERE window_id=$p0",row=>row.GetString(0),id).SingleOrDefault();

    private const string PluginColumns="revision,manifest,package,sha256,bindings";

    private static ManagedPlugin ReadPlugin(Microsoft.Data.Sqlite.SqliteDataReader row) => new(
        JsonSerializer.Deserialize<PluginManifest>(row.GetString(1))!,row.GetString(0),row.GetString(2),
        row.GetString(3),JsonSerializer.Deserialize<PluginBinding[]>(row.GetString(4))!);

    internal ManagedPlugin[] InstalledPlugins() => db.Read($"SELECT {PluginColumns} FROM managed_plugins ORDER BY id",ReadPlugin).ToArray();

    internal ManagedPlugin? FindPlugin(string id) =>
        db.Read($"SELECT {PluginColumns} FROM managed_plugins WHERE id=$p0",ReadPlugin,id).SingleOrDefault();

    internal void SavePluginCore(ManagedPlugin plugin,string? previousRevision,
        IReadOnlyList<(ManagedSkill Skill,Dictionary<string,byte[]> Files)> skills)
    {
        string id=plugin.Manifest.Id;
        if(FindPlugin(id)?.Revision!=previousRevision) throw PluginChanged();
        db.Exec("""
            INSERT INTO managed_plugins VALUES($p0,$p1,$p2,$p3,$p4,$p5)
            ON CONFLICT(id) DO UPDATE SET revision=excluded.revision,manifest=excluded.manifest,
                package=excluded.package,sha256=excluded.sha256,bindings=excluded.bindings
            """,id,plugin.Revision,JsonSerializer.Serialize(plugin.Manifest),plugin.Package,
            plugin.Sha256,JsonSerializer.Serialize(plugin.Bindings));
        var previous=new SkillRepository(db).Skills().Where(s=>s.PluginId==id).ToDictionary(s=>s.Name,StringComparer.OrdinalIgnoreCase);
        foreach(var (skill,files) in skills)
        {
            previous.Remove(skill.Name,out var prior);
            new SkillRepository(db).SaveSkillCore(prior==null?skill:skill with {Id=prior.Id},files,prior?.Revision);
        }
        foreach(var skill in previous.Values) new SkillRepository(db).RetireSkill(skill.Id,skill.Revision);
    }

    internal void DeletePluginCore(string id,string revision)
    {
        if(db.Exec("DELETE FROM managed_plugins WHERE id=$p0 AND revision=$p1",id,revision)!=1) throw PluginChanged();
        foreach(var skill in new SkillRepository(db).Skills().Where(s=>s.PluginId==id)) new SkillRepository(db).RetireSkill(skill.Id,skill.Revision);
    }

    private static WorkbenchError PluginChanged() => new("插件已变更，请重新打开配置",WorkbenchFailure.Conflict);
}
