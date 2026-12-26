using System.Text.Json;
using System.Text.RegularExpressions;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;
using Microsoft.Data.Sqlite;

namespace FF.AgentCollaboration.Application;

internal static partial class TaskGuidance
{
    private const string Entry = "用 collab_call 读协作技能或查 kb_search";
    private const int Limit = 200;
    private sealed record Route(string Skill,bool Search=false);
    private static readonly Route Develop=new("read_development_skill(kind=develop)");
    private static readonly Route Diagnose=new("read_development_skill(kind=ff-systematic-debugging,topic=root-cause-tracing)",true);
    private static readonly Route Review=new("read_development_skill(kind=review,topic=review-checklist)");
    private static readonly Route Release=new("read_collaboration_skill(topic=cards-and-workflows)，按授权发布");
    private static readonly Dictionary<string,Route> Routes=new(StringComparer.OrdinalIgnoreCase)
    {
        ["开发"]=Develop, ["develop"]=Develop, ["修改"]=Develop with {Search=true},
        ["排查"]=Diagnose, ["修复"]=Diagnose, ["debug"]=Diagnose,
        ["审核"]=Review, ["代码审核"]=Review, ["评审"]=Review, ["代码评审"]=Review, ["review"]=Review,
        ["发布"]=Release, ["发版"]=Release, ["release"]=Release,
        ["确认卡"]=new("read_collaboration_skill(topic=cards-and-workflows)"),
        ["消息"]=new("read_collaboration_skill(topic=messaging)"),
        ["密钥"]=new("read_collaboration_skill(topic=secrets)"),
        ["定时任务"]=new("read_collaboration_skill(topic=schedules)"),
        ["插件"]=new("read_collaboration_skill(topic=plugins)"),
        ["工作台操作"]=new("read_collaboration_skill(topic=workbench-guide)")
    };

    [GeneratedRegex(@"\A(?:@\S{1,80}[^\S\r\n]+)?(?:请(?:先)?\s*)?(?:【(?<label>[^】\r\n]{1,20})】|\[(?<label>[^\]\r\n]{1,20})\]|#?(?<label>[\p{L}-]{1,20})(?:[:：]|[^\S\r\n]+|\z))",RegexOptions.CultureInvariant)]
    private static partial Regex Label();

    [GeneratedRegex(@"(?:^|[\s；;])关键词\s*[:：]\s*(?<terms>[^\r\n；;]{1,100})",RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitTerms();

    [GeneratedRegex(@"[\p{L}\p{M}\p{N}][\p{L}\p{M}\p{N}_.-]{1,39}",RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    private static bool Eligible(InboxItem item) => item.ReplyTo==null &&
        (item.Source is InboxItem.ChatUser or InboxItem.PaneUser || Guid.TryParseExact(item.Source,"N",out _));

    private static (Route? Route,string? Query) Match(InboxItem item)
    {
        var text=item.Text[..Math.Min(item.Text.Length,256)].TrimStart();
        var label=Label().Match(text);
        if (!label.Success || !Routes.TryGetValue(label.Groups["label"].Value,out var route)) return default;
        if (!route.Search) return (route,null);
        var rest=text[label.Length..].TrimStart(' ','：',':');
        var explicits=ExplicitTerms().Match(rest);
        var terms=explicits.Success ? explicits.Groups["terms"].Value : rest;
        var words=Word().Matches(terms.Split('\n',2)[0]).Select(match=>match.Value)
            .Where(word=>word is not ("问题" or "关键词" or "一下" or "这个" or "请检查" or "验证"))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        return (route,words.Length==0 ? null : string.Join(' ',words));
    }

    // Reuse native short pointers for classified work so disk/index access stays outside the PTY writer.
    internal static bool UseNativePointer(InboxItem item) => Eligible(item) && Match(item).Route!=null;

    internal static string? ForReceipt(WorkbenchStore db,string grant,AgentWindow caller,InboxDelivery delivery,bool paneRecall=false)
    {
        try
        {
            if (db.DedicatedReader(caller.Id)) return null;
            var work=delivery.Items.Where(item=>Eligible(item) && db.MarkTaskGuidance(grant,caller,item.Id)).Select(Match).ToArray();
            if (work.Length==0) return null;
            var hints=work.Select(entry=>entry.Route?.Skill).OfType<string>().Distinct().ToArray();
            string guide=hints.FirstOrDefault() ?? Entry;
            int limit=Limit-InboxItem.GuidanceTag.Length;
            void Add(string part)
            {
                if (guide.Length+1+part.Length<=limit) guide+="；"+part;
            }

            string? query=work.Select(entry=>entry.Query).FirstOrDefault(value=>value!=null);
            // A mixed external delivery shares one prompt. Keep local knowledge out of it.
            if (!paneRecall && query!=null && delivery.Items.All(item=>Eligible(item) && item.FromTopic==null))
            {
                foreach (var hit in Search(db,caller,query))
                {
                    if (hit.Path.Any(c=>char.IsControl(c) || c=='|')) continue;
                    string title=string.Concat(hit.Title.Where(c=>!char.IsControl(c) && c!='|'));
                    string status=hit.Status is "planned" or "working" or "done" or "blocked" ? hit.Status : "未标注";
                    string head=guide.Contains("历史线索",StringComparison.Ordinal) ? "" : "历史线索（kb_read 核对） ";
                    Add($"{head}{title[..Math.Min(20,title.Length)]} [{status}] {hit.Path}");
                }
            }
            foreach (string skill in hints.Skip(1)) Add(skill);
            return guide;
        }
        catch (Exception error) when (error is SqliteException or WorkbenchError or IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Cannot prepare workbench task guidance: {0}",error.GetType().Name);
            return null;
        }
    }

    private static KnowledgeHit[] Search(WorkbenchStore db,AgentWindow caller,string query)
    {
        try { return WorkbenchKnowledgeService.SearchIndexed(db,caller,query); }
        catch (Exception error) when (error is SqliteException or WorkbenchError or IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Trace.TraceWarning("Task knowledge preview unavailable: {0}",error.GetType().Name);
            return [];
        }
    }
}
