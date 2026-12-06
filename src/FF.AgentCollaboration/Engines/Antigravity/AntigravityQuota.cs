using System.Globalization;
using System.Text.Json;

namespace FF.AgentCollaboration.Engines;

internal static class AntigravityQuota
{
    internal static async Task<EngineQuota> Read(string cwd, CancellationToken ct)
    {
        // 两份报表独立。某个套餐不提供积分、某一项失败或超时，另一项仍可展示。
        async Task<(int Code, string Output)> Query(params string[] args)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            try { return await EngineAuthentication.Command("antigravity", cwd, args, deadline.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (-1, ""); }
        }
        var usageHelp = Query("help", "usage");
        var generalHelp = Query("--help");
        await Task.WhenAll(usageHelp, generalHelp);
        var (usageCode, usageFlags) = await usageHelp;
        var (generalCode, flags) = await generalHelp;
        bool standaloneUsage = usageCode == 0 && usageFlags.Contains("--json", StringComparison.Ordinal) &&
            usageFlags.Contains("usage [", StringComparison.Ordinal);
        bool printCommands = generalCode == 0 && flags.Contains("--print", StringComparison.Ordinal) &&
            flags.Contains("--output-format", StringComparison.Ordinal) && flags.Contains("--disable-slash-commands", StringComparison.Ordinal);
        if (!standaloneUsage && !printCommands)
            return new(false, "此版本未提供可识别的非交互查询。请在 Antigravity 终端用 /usage 查看套餐额度、/credits 查看积分。", CheckedAt: DateTimeOffset.UtcNow) { Status = "unsupported" };

        // 部分版本仅支持 print 模式的斜杠命令；未知的位置参数可能被当作提示词。
        var usageQuery = standaloneUsage ? Query("usage", "--json") : Query("--print", "/usage", "--output-format", "json");
        var creditsQuery = printCommands ? Query("--print", "/credits", "--output-format", "json") : Task.FromResult((Code: -1, Output: ""));
        await Task.WhenAll(usageQuery, creditsQuery);
        return FromReports(await usageQuery, await creditsQuery);
    }

    internal static EngineQuota FromReports((int Code, string Output) usageReport, (int Code, string Output) creditReport)
    {
        var (code, output) = usageReport;
        var buckets = new List<ModelQuotaBucket>();
        if (code == 0 && Report(output) is { } usage && usage.TryGetProperty("groups", out var groups) && groups.ValueKind == JsonValueKind.Array)
        {
            foreach (var group in groups.EnumerateArray())
            {
                if (group.ValueKind != JsonValueKind.Object || !group.TryGetProperty("buckets", out var rows) || rows.ValueKind != JsonValueKind.Array) continue;
                foreach (var row in rows.EnumerateArray())
                {
                    if (row.ValueKind != JsonValueKind.Object || Field(row, "disabled").ValueKind == JsonValueKind.True) continue;
                    var fraction = Field(row, "remaining_fraction");
                    decimal? percent = fraction.ValueKind == JsonValueKind.Number && fraction.TryGetDecimal(out var f) && f is >= 0 and <= 1
                        ? Math.Round(f * 100, 2) : null;
                    var amount = Integer(row, "remaining_amount");
                    if (percent == null && amount == null) continue;
                    long? reset = DateTimeOffset.TryParse(Text(row, "reset_time"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
                        ? time.ToUnixTimeSeconds() : null;
                    buckets.Add(new(Text(group, "name") ?? "模型组", Text(row, "name") ?? Text(row, "window") ?? Text(row, "id") ?? "额度",
                        percent, amount, reset, Text(row, "window")));
                }
            }
        }

        QuotaCredits? credits = null;
        if (creditReport.Code == 0 && Report(creditReport.Output) is { } data && Integer(data, "remaining_credits") is long balance)
            credits = new(balance.ToString(CultureInfo.InvariantCulture), false);
        if (buckets.Count == 0 && credits == null &&
            (NeedsLogin(code, output) || NeedsLogin(creditReport.Code, creditReport.Output)))
            return new(false, "请先登录 Antigravity，再刷新额度。", CheckedAt: DateTimeOffset.UtcNow) { Status = "signed-out" };

        var limits = buckets.Where(b => b.RemainingPercent.HasValue);
        var lowest = limits.Where(b => b.Group.Contains("Gemini", StringComparison.OrdinalIgnoreCase)).MinBy(b => b.RemainingPercent)
            ?? limits.MinBy(b => b.RemainingPercent);
        QuotaWindow? primary = lowest?.RemainingPercent is decimal remaining ? new(100 - remaining, remaining, null, lowest.ResetsAt) : null;
        string? message = credits == null ? "积分暂不可用，可在 Antigravity 终端用 /credits 查看。" : null;
        if (buckets.Count == 0) message = "CLI 未返回可显示的模型额度。 " + message;
        return new(buckets.Count != 0 || credits != null, message, primary, Credits: credits, CheckedAt: DateTimeOffset.UtcNow) { Buckets = buckets };
    }

    private static bool NeedsLogin(int code, string output) => code != 0 &&
        (output.Contains("sign in", StringComparison.OrdinalIgnoreCase) || output.Contains("not logged in", StringComparison.OrdinalIgnoreCase));

    private static JsonElement? Report(string output)
    {
        try
        {
            using var document = JsonDocument.Parse(output);
            var root = document.RootElement;
            var command = Field(root, "command");
            var data = command.ValueKind == JsonValueKind.Object ? Field(command, "data") : root;
            return data.ValueKind == JsonValueKind.Object ? data.Clone() : null;
        }
        catch (JsonException) { return null; }
    }

    private static JsonElement Field(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;
    private static string? Text(JsonElement obj, string name) =>
        Field(obj, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static long? Integer(JsonElement obj, string name) =>
        Field(obj, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number) && number >= 0 ? number : null;
}
