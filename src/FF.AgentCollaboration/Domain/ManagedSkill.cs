using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace FF.AgentCollaboration.Domain;

internal sealed record ManagedSkill(string Id, string Name, string Description, string Scope, string? ProjectPath,
    string[] Engines, bool Enabled, string Revision, bool Deleted,string? PluginId=null);
internal sealed record SkillFileInput(string Path, byte[] Data);
internal sealed record SkillEdit(string? Content, string Scope="global", string? ProjectPath=null, string[]? Engines=null,
    bool Enabled=true, string? Revision=null, SkillFileInput[]? Files=null, string? Name=null, string? Description=null);
internal sealed record SkillTarget(string Engine,string Project,string Name);
internal sealed record SkillResult(ManagedSkill? Skill, List<string> Issues);
internal sealed record NativeSkillRemoval(string Id,string Path,string Revision,Dictionary<string,string> Files,
    string[] Directories,bool Moved);

internal sealed record PlatformSkill(string Name, string Title)
{
    internal const string Collaboration = "ff-agent-collab";
    internal const string Development = "ff-develop";
    internal const string Review = "ff-code-review";
    internal const string Knowledge = "ff-acp-knowledge";

    internal static IReadOnlyList<PlatformSkill> All { get; } = Array.AsReadOnly<PlatformSkill>(
        [
            new(Collaboration, "窗口协作规范"),
            new(Development, "开发流程"),
            new("ff-logic-chain", "需求定稿与逻辑链"),
            new("ff-plan-develop", "任务计划与接续"),
            new("ff-coding-discipline", "工程规范"),
            new("ff-codebase-design", "模块与接口设计"),
            new("ff-frontend-design", "界面与交互设计"),
            new("ff-test-driven-development", "测试驱动开发"),
            new("ff-systematic-debugging", "系统化调试"),
            new("ff-verification-before-completion", "交付前验证"),
            new(Review, "代码审核"),
            new(Knowledge, "知识检索与沉淀"),
            new("ff-git-delivery", "Git 交付")
        ]);

    internal static IReadOnlyList<string> DevelopmentKinds { get; } = Array.AsReadOnly<string>(
        ["develop", "review", .. All.Where(skill => skill.Name != Collaboration).Select(skill => skill.Name)]);
}

internal static class SkillMarkdown
{
    internal const int DocumentLimit = 512 * 1024;
    internal static readonly UTF8Encoding Utf8 = new(false, true);

    internal static string Template(string name,string description) =>
        "---\nname: "+JsonSerializer.Serialize(name)+"\ndescription: "+JsonSerializer.Serialize(description)+"\n---\n\n# "+name+"\n";

    internal static (string Name,string Description) Parse(string text)
    {
        if(Utf8.GetByteCount(text)>DocumentLimit || text.Contains('\0')) throw new WorkbenchError("SKILL.md 需要是 512 KiB 以内的 UTF-8 文本");
        using var reader=new StringReader(text.TrimStart('\uFEFF'));
        if(reader.ReadLine()?.TrimEnd()!="---") throw new WorkbenchError("SKILL.md 需要以 YAML 元数据开头");
        var header=new StringBuilder();
        while(reader.ReadLine() is { } line && header.Length<=32768)
        {
            if(line.TrimEnd()!="---") { header.AppendLine(line); continue; }
            try
            {
                var yaml=new YamlStream();
                yaml.Load(new StringReader(header.ToString()));
                if(yaml.Documents.Count!=1 || yaml.Documents[0].RootNode is not YamlMappingNode map) break;
                string? Field(string key)=>map.Children.TryGetValue(new YamlScalarNode(key),out var value) ? (value as YamlScalarNode)?.Value : null;
                string name=Field("name")??"", description=Field("description")?.Trim()??"";
                if(!Regex.IsMatch(name,@"\A[a-z0-9]+(?:-[a-z0-9]+)*\z") || name.Length>64 || PlatformSkill.All.Any(skill => skill.Name == name) ||
                    Regex.IsMatch(name,@"\A(?:con|prn|nul|aux|com[0-9]|lpt[0-9])\z") || description.Length is 0 or >1024)
                    throw new WorkbenchError("请填写有效的技能名及说明。名称限 64 位小写字母、数字和短横线，平台内置技能名称保留");
                return (name,description);
            }
            catch(YamlException) { break; }
        }
        throw new WorkbenchError("请检查 SKILL.md 的 YAML 元数据、name 与 description");
    }
}
