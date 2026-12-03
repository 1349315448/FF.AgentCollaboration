using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using YamlDotNet.RepresentationModel;

namespace FF.AgentCollaboration.Engines;

internal sealed record DeepSeekBalance(string Currency,decimal Total,decimal ToppedUp,decimal Granted,bool Available) : ITerminalBalance
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler { AllowAutoRedirect=false })
        { Timeout=TimeSpan.FromSeconds(5),MaxResponseContentBufferSize=65536 };
    public string Money(decimal value) => (Currency=="CNY" ? "¥" : "$")+value.ToString("0.00####",CultureInfo.InvariantCulture);
    public string Summary => $"{Money(Total)} {Currency}（充值 {Money(ToppedUp)}，赠金 {Money(Granted)}）";
    internal EngineQuota Quota() => new(true,(Available ? "可用余额 " : "余额不足 ")+Summary,
        Credits:new(Money(Total)+" "+Currency,false),CheckedAt:DateTimeOffset.UtcNow);

    internal static async Task<DeepSeekBalance?> Fetch(string cwd,CancellationToken ct)
    {
        string? configured=Environment.GetEnvironmentVariable("DEEPSEEK_BASE_URL")
            ?? DeepSeekEngine.ReadDotEnvKey(Path.Combine(DeepSeekEngine.ResolveDshHome(),".env"),"DEEPSEEK_BASE_URL")
            ?? DeepSeekEngine.ReadDotEnvKey(Path.Combine(cwd,".env"),"DEEPSEEK_BASE_URL");
        if (!Official(configured) || !OfficialProfile(DeepSeekEngine.ResolveDshHome())) return null;
        var (key,_)=DeepSeekEngine.Credential(cwd);
        if (string.IsNullOrEmpty(key) || key.Any(char.IsControl)) return null;
        using var request=new HttpRequestMessage(HttpMethod.Get,"https://api.deepseek.com/user/balance");
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",key);
        try
        {
            using var response=await Client.SendAsync(request,ct);
            if (!response.IsSuccessStatusCode) return null;
            using var data=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            return Parse(data.RootElement);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or OperationCanceledException) { return null; }
    }

    private static bool Official(string? url) => string.IsNullOrWhiteSpace(url) ||
        Uri.TryCreate(url,UriKind.Absolute,out var address) && address.Scheme=="https" &&
        address.IdnHost=="api.deepseek.com" && address.IsDefaultPort && address.UserInfo.Length==0;

    // The user's ACP overlay can override the official provider independently of DEEPSEEK_BASE_URL.
    private static bool OfficialProfile(string home)
    {
        string path=Path.Combine(home,"profiles","acp","cordis.patch.yml");
        if (!File.Exists(path)) return true;
        try
        {
            using var reader=File.OpenText(path);
            var yaml=new YamlStream();
            yaml.Load(reader);
            if (yaml.Documents.Count!=1 || yaml.Documents[0].RootNode is not YamlSequenceNode patches) return false;
            return CheckEntries(patches);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or YamlDotNet.Core.YamlException) { return false; }
    }

    private static bool CheckEntries(YamlSequenceNode entries,int depth=0)
    {
        if (depth>32) return false;
        foreach (var entry in entries.Children.OfType<YamlMappingNode>())
        {
            if (entry.Children.TryGetValue("insert",out var nested) && nested is YamlSequenceNode added && !CheckEntries(added,depth+1)) return false;
            if (!entry.Children.TryGetValue("id",out var id) || (id as YamlScalarNode)?.Value!="llm-deepseek") continue;
            if (entry.Children.TryGetValue("config",out var config) && config is YamlMappingNode settings &&
                settings.Children.TryGetValue("baseURL",out var url) &&
                (url is not YamlScalarNode scalar || !Official(scalar.Value))) return false;
        }
        return true;
    }

    internal static DeepSeekBalance? Parse(JsonElement data)
    {
        if (data.ValueKind!=JsonValueKind.Object || !data.TryGetProperty("is_available",out var available) ||
            available.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            !data.TryGetProperty("balance_infos",out var entries) || entries.ValueKind!=JsonValueKind.Array) return null;
        DeepSeekBalance? first=null;
        foreach (var row in entries.EnumerateArray())
        {
            if (row.ValueKind!=JsonValueKind.Object || !row.TryGetProperty("currency",out var code) ||
                code.ValueKind!=JsonValueKind.String || code.GetString() is not ("CNY" or "USD") ||
                !Amount(row,"total_balance",out var total) || !Amount(row,"topped_up_balance",out var topped) ||
                !Amount(row,"granted_balance",out var granted)) continue;
            var balance=new DeepSeekBalance(code.GetString()!,total,topped,granted,available.GetBoolean());
            if (balance.Currency=="CNY") return balance;
            first??=balance;
        }
        return first;
    }

    private static bool Amount(JsonElement row,string name,out decimal amount)
    {
        amount=0;
        return row.TryGetProperty(name,out var value) && value.ValueKind==JsonValueKind.String &&
            decimal.TryParse(value.GetString(),NumberStyles.AllowDecimalPoint|NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out amount);
    }
}

internal sealed class DeepSeekTerminalExtension : IPlatformTerminalExtension
{
    public async Task<ITerminalBalance?> FetchBalance(string project,CancellationToken ct) =>
        await DeepSeekBalance.Fetch(project,ct);
}
