using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Engines;

internal static class ClaudeQuota
{
    internal static bool HasCustomStatusLine(string cwd)
    {
        string config=Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".claude");
        var paths=new List<string>{Path.Combine(config,"settings.json")};
        for (var dir=new DirectoryInfo(cwd);dir!=null;dir=dir.Parent)
            foreach(var name in new[]{"settings.json","settings.local.json"}) paths.Add(Path.Combine(dir.FullName,".claude",name));
        try { return paths.Any(path=>EngineAuthentication.Settings(path) is JsonObject obj && obj.ContainsKey("statusLine")); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return true; }
    }

    private static string FileFor(string root,AgentWindow w) => Path.Combine(root,"engine-profiles",w.Id,"claude-quota",w.Session+".json");

    internal static async Task<int> Capture()
    {
        string? root=Environment.GetEnvironmentVariable("FF_CLAUDE_WORKBENCH_ROOT"),grant=Environment.GetEnvironmentVariable("FF_P0_WINDOW_GRANT");
        if (!Path.IsPathFullyQualified(root??"") || string.IsNullOrEmpty(grant)) return 1;
        try
        {
            var data=await JsonNode.ParseAsync(Console.OpenStandardInput());
            if (!Guid.TryParseExact((string?)data?["session_id"],"D",out var id)) return 0;
            using var store=new WorkbenchStore(root!);
            var w=store.Caller(grant);
            if(w.Engine!="claude" || !string.Equals(w.Session,id.ToString("D"),StringComparison.OrdinalIgnoreCase)) return 1;
            if (data?["model"] is JsonObject model) store.ObserveModel(w,(string?)model["id"] ?? (string?)model["display_name"]);
            var quota=Parse(data?["rate_limits"]);
            var path=FileFor(root!,w);
            TopicArchive.CheckPath(path);
            if (!quota.Supported) { if(File.Exists(path)) File.Delete(path); return 0; }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            TopicArchive.Publish(path,JsonSerializer.Serialize(quota),overwrite:true);
            Console.WriteLine(string.Join(" · ",quota.Buckets!.Select(b=>$"{b.Name} {b.RemainingPercent}%")));
            return 0;
        }
        catch(Exception ex) when(ex is IOException or JsonException or UnauthorizedAccessException or WorkbenchError) { return 1; }
    }

    internal static EngineQuota Parse(JsonNode? limits)
    {
        var rows=new List<ModelQuotaBucket>();
        foreach(var (key,label) in new[]{("five_hour","5 小时"),("seven_day","每周"),("spend_limit","支出限额")})
            if(limits?[key] is JsonObject row && SubscriptionQuota.Remaining(row["used_percentage"]) is decimal p)
                rows.Add(new("Claude",label,p,null,SubscriptionQuota.Reset(row["resets_at"]),label));
        return SubscriptionQuota.Result(rows,"Claude 尚未返回订阅额度。");
    }

    internal static EngineQuota Read(string? root,string cwd)
    {
        if(root!=null)
        {
            using var db=new WorkbenchStore(root);
            var paths=db.Windows().Where(w=>w.Engine=="claude" && Guid.TryParseExact(w.Session,"D",out _) && ProjectFolders.Same(cwd,w.Project))
                .Select(w=>FileFor(root,w)).Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc);
            foreach(var path in paths)
            {
                var quota=JsonSerializer.Deserialize<EngineQuota>(File.ReadAllText(path));
                if(quota?.CheckedAt is not {} at || DateTimeOffset.UtcNow-at>TimeSpan.FromMinutes(5)) continue;
                var rows=quota.Buckets?.Where(b=>b.ResetsAt==null || b.ResetsAt>DateTimeOffset.UtcNow.ToUnixTimeSeconds()).ToList();
                if(rows is { Count:>0 }) return SubscriptionQuota.Result(rows,"") with { CheckedAt=at };
            }
        }
        return SubscriptionQuota.Missing("Claude 会在原生回复后上报订阅额度；已有自定义状态栏时请使用 /usage。");
    }
}
