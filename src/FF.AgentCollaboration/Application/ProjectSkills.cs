using System.Text;
using System.Text.Json.Serialization;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Engines;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Application;

internal static class ProjectSkills
{
    internal sealed record Choice(string Key,string Name,string Origin,string[] Engines,
        [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? Title=null);
    private static readonly Choice[] BuiltIns=PlatformSkill.All
        .Select(skill=>new Choice("platform/"+skill.Name,skill.Name,"平台内置",[],skill.Title)).ToArray();
    private sealed record Entry(Choice Choice,string? Directory=null,string? ManagedId=null);

    // Only the server's inventory supplies file paths. A message reference is a lookup key.
    private static IEnumerable<Entry> Inventory(WorkbenchStore db,string project)
    {
        foreach(var skill in db.Skills().Where(skill=>skill.Enabled && skill.PluginId==null &&
            skill.Scope=="project" && ProjectFolders.Same(skill.ProjectPath,project)))
            yield return new Entry(new Choice("project/"+skill.Name,skill.Name,"项目托管",skill.Engines),ManagedId:skill.Id);

        var (native,issues)=EngineSkillRoots.Inventory(project,projectOnly:true);
        if (issues.Count>0) System.Diagnostics.Trace.TraceWarning("Project skill scan incomplete for {0} roots",issues.Count);
        foreach(var skill in native)
        {
            if (skill.Name.Length>128 || skill.Name.Any(c=>!char.IsLetterOrDigit(c) && c is not ('-' or '_' or '.'))) continue;
            string origin=Path.GetRelativePath(project,skill.Path).Split(Path.DirectorySeparatorChar)[0];
            yield return new Entry(new Choice(origin+"/"+skill.Name,skill.Name,origin,skill.Engines),Directory:skill.Path);
        }
    }

    internal static Choice[] List(WorkbenchStore db,string project) =>
        Inventory(db,project).Select(item=>item.Choice).OrderBy(item=>item.Name,StringComparer.OrdinalIgnoreCase)
            .ThenBy(item=>item.Origin,StringComparer.Ordinal).Concat(BuiltIns).ToArray();

    internal static string Read(WorkbenchStore db,AgentWindow caller,string key)
    {
        if (db.DedicatedReader(caller.Id))
            throw new WorkbenchError("专用审阅窗口不能读取项目技能",WorkbenchFailure.Forbidden);
        if (key.StartsWith("platform/",StringComparison.Ordinal))
        {
            var skill=BuiltIns.FirstOrDefault(item=>item.Key==key)
                ?? throw new WorkbenchError("未找到该平台技能，请重新选择",WorkbenchFailure.NotFound);
            return CollaborationSkill.ReadPlatform(skill.Name,null).Content;
        }
        var project=db.LogicalProject(caller.Project);
        var entry=Inventory(db,project).FirstOrDefault(item=>item.Choice.Key==key &&
            (item.Choice.Engines.Length==0 || item.Choice.Engines.Contains(caller.Engine)));
        if (entry==null) throw new WorkbenchError("当前项目或引擎找不到该技能，请重新选择",WorkbenchFailure.NotFound);
        try
        {
            var bytes=entry.ManagedId is string id ? db.SkillPackage(id)["SKILL.md"]
                : SkillFiles.ReadFile(Path.Combine(entry.Directory!,"SKILL.md"),SkillMarkdown.DocumentLimit);
            return SkillMarkdown.Utf8.GetString(bytes);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            throw new WorkbenchError("项目技能暂时无法读取，请检查 SKILL.md 及其 UTF-8 编码",WorkbenchFailure.Unavailable);
        }
    }
}
