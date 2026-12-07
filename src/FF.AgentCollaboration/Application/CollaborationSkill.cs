using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Application;

internal sealed record SkillTopic(string Id,string Title);
internal sealed record PlatformSkillDocument(string Content,IReadOnlyList<SkillTopic> Topics);

internal static class CollaborationSkill
{
    internal const string Id = "collab_skill";
    private const string Marker = "<!-- Managed by FF.AgentCollaboration -->";
    private static readonly Dictionary<string,IReadOnlyList<SkillTopic>> References=new(StringComparer.Ordinal)
    {
        [PlatformSkill.Collaboration]=[
            new("messaging","消息与交付"),
            new("cards-and-workflows","确认卡与流程"),
            new("secrets","密钥管理"),
            new("schedules","定时任务"),
            new("plugins","插件管理"),
            new("workbench-guide","工作台操作"),
            new("cli-reference","CLI 命令与示例")
        ],
        [PlatformSkill.Review]=[new("review-checklist","代码审核细项清单")],
        ["ff-frontend-design"]=[
            new("ui-details","UI 细节质量指南"),
            new("interaction-and-self-review","交互健壮性与交付自检")
        ],
        ["ff-systematic-debugging"]=[
            new("root-cause-tracing","根因回溯指南"),
            new("condition-based-waiting","条件等待替代固定延时")
        ],
        ["ff-test-driven-development"]=[new("testing-anti-patterns","测试反模式清单")]
    };

    internal static IReadOnlyList<SkillTopic> Topics(string skill) => References.GetValueOrDefault(skill)??[];
    internal static string Read(string? topic=null) => ReadDocument(PlatformSkill.Collaboration,topic);

    internal static PlatformSkillDocument ReadPlatform(string name,string? topic)
    {
        var skill = PlatformSkill.All.FirstOrDefault(skill => StringComparer.OrdinalIgnoreCase.Equals(skill.Name, name))
            ?? throw new WorkbenchError("未找到该平台技能", WorkbenchFailure.NotFound);
        return new(ReadDocument(skill.Name,topic),Topics(skill.Name));
    }

    internal static string ReadDevelopment(string? kind,string? topic=null)
    {
        if (kind == null || !PlatformSkill.DevelopmentKinds.Contains(kind, StringComparer.Ordinal))
            throw new WorkbenchError("请选择已列出的开发技能");
        return ReadDocument(kind switch
        {
            "develop" => PlatformSkill.Development,
            "review" => PlatformSkill.Review,
            _ => kind
        },topic);
    }
    internal static string ReadTeam(bool leader) => ReadFile(leader ? "ff-team-leader" : "ff-team-member");

    private static string ReadDocument(string skill,string? topic)
    {
        if(topic==null) return ReadFile(skill);
        var reference=Topics(skill).FirstOrDefault(item=>StringComparer.Ordinal.Equals(item.Id,topic))
            ?? throw new WorkbenchError("请选择该技能目录中列出的专题");
        string path=Path.Combine(Plugins.PluginLayout.Under(AppContext.BaseDirectory,"skills"),skill,"references",reference.Id+".md");
        using var file=ProjectFileBrowser.OpenVerified(path);
        using var reader=new StreamReader(file);
        return reader.ReadToEnd();
    }

    internal static string ReadFile(string folder)
    {
        string path = Path.Combine(Plugins.PluginLayout.Under(AppContext.BaseDirectory, "skills"), folder, "SKILL.md");
        try { return File.ReadAllText(path); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new WorkbenchError($"缺少协作平台技能文件，请从发布包恢复此文件：{path}");
        }
    }

    // 老版本在用户目录安装技能。只移走带平台标记的入口，保留原文和个人同名技能。
    internal static HealthItem Inspect(bool retireLegacy = false)
    {
        string home = Environment.GetEnvironmentVariable("USERPROFILE") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new[] { Environment.GetEnvironmentVariable("CODEX_HOME") ?? Path.Combine(home, ".codex"),
            Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") ?? Path.Combine(home, ".claude"), Path.Combine(home, ".agents") };
        var issues = new List<string>();
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string path = Path.Combine(root, "skills", "ff-agent-collab", "SKILL.md");
            try
            {
                if (!Path.IsPathFullyQualified(path)) throw new IOException("需要绝对目录");
                TopicArchive.CheckPath(path);
                if (!File.Exists(path) || !File.ReadLines(path).Contains(Marker, StringComparer.Ordinal)) continue;
                if (!retireLegacy) throw new IOException("发现旧版全局副本，可备份并移出技能列表");
                File.Move(path, path + "." + Guid.NewGuid().ToString("N") + ".bak");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or WorkbenchError or ArgumentException)
            { issues.Add(path + " · " + error.Message); }
        }
        return new(Id, "窗口协作规范 (ff-agent-collab)", issues.Count == 0,
            issues.Count == 0 ? "通过 FF.AgentCollaboration agent read-collaboration-skill 读取" : string.Join("；", issues),
            issues.Count == 0 ? null : "skill");
    }
}
