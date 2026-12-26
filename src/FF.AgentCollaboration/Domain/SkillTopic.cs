namespace FF.AgentCollaboration.Domain;

internal sealed record SkillTopic(string Id,string Title)
{
    private static readonly Dictionary<string,IReadOnlyList<SkillTopic>> References=new(StringComparer.Ordinal)
    {
        [PlatformSkill.Collaboration]=[
            new("messaging","消息与交付"),
            new("cards-and-workflows","确认卡与流程"),
            new("secrets","变量配置"),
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

    internal static IReadOnlyList<SkillTopic> For(string skill) => References.GetValueOrDefault(skill)??[];
}
