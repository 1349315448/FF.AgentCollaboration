using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace FF.AgentCollaboration.Engines;

internal static class SubscriptionQuota
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(7), MaxResponseContentBufferSize = 131072 };

    internal static EngineQuota Missing(string message, string status = "unavailable") =>
        new(false,message,CheckedAt: DateTimeOffset.UtcNow) { Status = status };

    internal static EngineQuota Result(List<ModelQuotaBucket> buckets,string empty)
    {
        if (buckets.Count == 0) return Missing(empty);
        var windows = buckets.Where(b=>b.RemainingPercent.HasValue).Select(b=>
            new QuotaWindow(100-b.RemainingPercent!.Value,b.RemainingPercent.Value,null,b.ResetsAt)).ToArray();
        return new(true,null,windows.FirstOrDefault(),windows.Skip(1).FirstOrDefault(),CheckedAt: DateTimeOffset.UtcNow) { Buckets=buckets };
    }

    internal static decimal? Number(JsonNode? node) => node is JsonValue v && v.TryGetValue<decimal>(out var amount) && amount>=0 ? amount : null;
    internal static decimal? Remaining(JsonNode? used) => Number(used) is decimal pct && pct<=100 ? 100-pct : null;
    internal static long? Reset(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<string>(out var text) && DateTimeOffset.TryParse(text,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var dt))
            return dt.ToUnixTimeSeconds();
        if (v.TryGetValue<long>(out var n) && n>0) return n>=1_000_000_000_000 ? n/1000 : n;
        return null;
    }

    private static async Task<EngineQuota> Get(string endpoint,string key,bool bearer,Func<JsonNode,EngineQuota> parse,CancellationToken ct)
    {
        if (key.Any(char.IsControl)) return Missing("套餐查询凭据格式无效。");
        using var req=new HttpRequestMessage(HttpMethod.Get,endpoint);
        if (bearer) req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",key);
        else req.Headers.Add("Authorization",key);
        using var response=await Client.SendAsync(req,ct);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return Missing("当前凭据未获此套餐的用量查询权限。");
        if (!response.IsSuccessStatusCode) return Missing($"套餐用量查询暂不可用（HTTP {(int)response.StatusCode}）。");
        var data=JsonNode.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        return data is JsonObject ? parse(data) : Missing("套餐用量响应格式无法识别。");
    }

    internal static Task<EngineQuota> OpenCode(CancellationToken ct)
    {
        string? key=Environment.GetEnvironmentVariable("OPENCODE_API_KEY");
        if (string.IsNullOrWhiteSpace(key))
        {
            string data=Environment.GetEnvironmentVariable("XDG_DATA_HOME") ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".local","share");
            if (Path.IsPathFullyQualified(data) && EngineAuthentication.Settings(Path.Combine(data,"opencode","auth.json"))?["opencode-go"] is JsonObject auth &&
                (string?)auth["type"]=="api") key=(string?)auth["key"];
        }
        return string.IsNullOrWhiteSpace(key) ? Task.FromResult(Missing("当前没有 OpenCode Go API 凭据。其他模型连接的用量请查看对应提供方。","unconfigured"))
            : Get("https://opencode.ai/inference/go/v1/usage",key,true,ParseGo,ct);
    }

    internal static EngineQuota ParseGo(JsonNode data)
    {
        var rows=new List<ModelQuotaBucket>();
        foreach(var (field,label) in new[]{("rolling","5 小时"),("weekly","每周"),("monthly","每月")})
            if(data["usage"]?[field] is JsonObject row && Remaining(row["percent"]) is decimal pct)
                rows.Add(new("OpenCode Go",label,pct,null,Reset(row["resetsAt"]),label));
        return Result(rows,"Go 套餐未返回可识别的额度窗口。");
    }

    internal static List<ModelQuotaBucket> BailianWindows(string plan, JsonNode? report)
    {
        var rows = new List<ModelQuotaBucket>();
        if (report is not JsonObject obj) return rows;
        var data = obj["data"] as JsonObject ?? obj;
        if (plan == "coding-plan")
        {
            foreach (var (key, label) in new[] { ("per5Hour", "5 小时"), ("perWeek", "每周"), ("perBillMonth", "账单月") })
                if (data[key] is JsonObject row && Number(row["percentage"]) is decimal used && used <= 1)
                {
                    decimal? remaining = Number(row["totalQuota"]) - Number(row["usedQuota"]);
                    rows.Add(new("百炼 Coding Plan", label, 100 * (1 - used), remaining >= 0 ? remaining : null,
                        Reset(row["resetTime"]), label, "次"));
                }
        }
        else if (plan == "token-plan")
        {
            foreach (var (field, value) in data)
            {
                var match = System.Text.RegularExpressions.Regex.Match(field, @"^per([1-9][0-9]{0,3})(Hour|Day|Week|Month)Percentage$");
                if (!match.Success || Number(value) is not decimal used || used > 1) continue;
                string count = match.Groups[1].Value;
                string label = match.Groups[2].Value switch
                {
                    "Hour" => count + " 小时", "Day" => count + " 天",
                    "Week" => count == "1" ? "每周" : count + " 周",
                    _ => count == "1" ? "每月" : count + " 个月"
                };
                rows.Add(new("百炼 Token Plan", label, 100 * (1 - used), null,
                    Reset(data[field[..^"Percentage".Length] + "ResetTime"]), label));
            }
        }
        return rows;
    }

    internal static Task<EngineQuota> ZCode(CancellationToken ct)
    {
        string? key=Environment.GetEnvironmentVariable("ZAI_API_KEY"), domestic=Environment.GetEnvironmentVariable("ZHIPUAI_API_KEY");
        if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(domestic))
            return Task.FromResult(Missing("同时配置了 Z.ai 和智谱 API Key，请在 ZCode 选择对应连接并查看套餐。"));
        var host=string.IsNullOrWhiteSpace(key)?"open.bigmodel.cn":"api.z.ai";
        if (string.IsNullOrWhiteSpace(key)) key=domestic;
        if (string.IsNullOrWhiteSpace(key) && Uri.TryCreate(Environment.GetEnvironmentVariable("ANTHROPIC_BASE_URL"),UriKind.Absolute,out var url) &&
            url.Scheme=="https" && url.IsDefaultPort && url.UserInfo.Length==0 && url.IdnHost is ("api.z.ai" or "open.bigmodel.cn") &&
            url.AbsolutePath.TrimEnd('/')=="/api/anthropic")
        {
            key=Environment.GetEnvironmentVariable("ANTHROPIC_AUTH_TOKEN");
            host=url.IdnHost;
        }
        return string.IsNullOrWhiteSpace(key) ? Task.FromResult(Missing("查询 Coding Plan 需要 ZAI_API_KEY 或 ZHIPUAI_API_KEY。使用原生登录时可在 ZCode 的使用统计查看。","unconfigured"))
            : Get("https://"+host+"/api/monitor/usage/quota/limit",key,false,ParseGlm,ct);
    }

    internal static EngineQuota ParseGlm(JsonNode data)
    {
        var rows=new List<ModelQuotaBucket>();
        foreach(var row in data["data"]?["limits"] as JsonArray ?? [])
        {
            string? label=((string?)row?["type"],(int?)row?["unit"],(int?)row?["number"]) switch {
                ("TOKENS_LIMIT",3,5)=>"5 小时",("TOKENS_LIMIT",6,_)=>"每周",("TIME_LIMIT",5,1)=>"MCP 月度",_=>null };
            if(label!=null && Remaining(row?["percentage"]) is decimal pct)
                rows.Add(new("GLM Coding Plan",label,pct,Number(row?["remaining"]),Reset(row?["nextResetTime"]),label));
        }
        return Result(rows,"当前连接未返回可显示的 Coding Plan 额度。");
    }
}
