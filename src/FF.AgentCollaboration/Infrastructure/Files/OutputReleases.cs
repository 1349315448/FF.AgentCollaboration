using System.Security.Cryptography;
using System.Text.Json;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Files;

// 路径只用于分组。只有受管发布计划成功回执和本地字节同时吻合才允许清理旧包。
internal sealed class OutputReleases
{
    internal sealed record Package(string Product, string Rid, Version Version, string Name)
    {
        internal string Group => $"{(Product=="workbench"?"工作台":"信令")} · {Rid} · v{Version}";
    }
    private readonly Dictionary<Package, string> published = [];
    private readonly HashSet<Package> recent = [];

    internal OutputReleases(IEnumerable<(string Tool,string Output)> receipts, IEnumerable<Package> local)
    {
        foreach (var (tool,output) in receipts)
        {
            try
            {
                using var flow=JsonDocument.Parse(output);
                void Inspect(string step,JsonElement content)
                {
                    if (step is not ("publish_github_release" or "publish_signaling_release")) return;
                    foreach(var part in content.EnumerateArray())
                    {
                        using var report=JsonDocument.Parse(part.GetProperty("text").GetString()??"");
                        Record(report.RootElement,step=="publish_signaling_release");
                    }
                }
                var root=flow.RootElement;
                if (tool!="发布计划")
                {
                    if (!root.GetProperty("isError").GetBoolean()) Inspect(tool,root.GetProperty("content"));
                }
                else if (root.GetProperty("status").GetString()=="completed")
                    foreach(var step in root.GetProperty("results").EnumerateObject()) Inspect(step.Name,step.Value);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
            {
                // 旧版、截断或不完整的回执不能作为副本凭据。
                continue;
            }
        }
        foreach (var group in local.GroupBy(x=>(x.Product,x.Rid)))
            foreach (var item in group.OrderByDescending(x=>x.Version).Distinct().Take(2)) recent.Add(item);
    }

    private void Record(JsonElement report,bool signal)
    {
        if (!report.GetProperty("published").GetBoolean() || report.GetProperty("dryRun").GetBoolean()) return;
        string tag=(signal?"signaling-v":"v")+report.GetProperty("version").GetString();
        if (report.GetProperty("tag").GetString()!=tag) return;
        var prefix=$"https://github.com/{report.GetProperty("repo").GetString()}/releases/download/{tag}/";
        foreach(var asset in report.GetProperty("assets").EnumerateArray())
        {
            var url=asset.GetProperty("url").GetString();
            if (url==null || !url.StartsWith(prefix,StringComparison.Ordinal)) continue;
            var item=Parse($"{(signal?"signal":"workbench")}-release/{report.GetProperty("version").GetString()}/{url[prefix.Length..]}");
            if (item!=null && asset.GetProperty("product").GetString()==item.Product && asset.GetProperty("rid").GetString()==item.Rid)
                published[item]=asset.GetProperty("sha256").GetString()??"";
        }
    }

    internal static Package? Parse(string path)
    {
        var parts=path.Split('/');
        if(parts.Length!=3 || parts[0] is not ("workbench-release" or "signal-release") ||
           !Version.TryParse(parts[1],out var version) || version.ToString()!=parts[1]) return null;
        bool signal=parts[0]=="signal-release";
        foreach(var rid in new[]{"win-x64","linux-x64","linux-arm64"})
        {
            if(signal && rid!="linux-x64") continue;
            var name="FF.AgentCollaboration"+(signal?".Signaling":"")+"-"+rid+(rid=="win-x64"?".zip":".tar.gz");
            if (parts[2]==name) return new(signal?"signaling":"workbench",rid,version,name);
        }
        return null;
    }

    internal (string Category,string Reason) Check(Package package,string path)
    {
        if(recent.Contains(package)) return ("keep","本产品、平台最近两版");
        if(!published.TryGetValue(package,out var hash)) return ("keep","未核实发布副本");
        using var stream=ProjectFileBrowser.OpenVerified(path);
        return Convert.ToHexString(SHA256.HashData(stream)).Equals(hash,StringComparison.OrdinalIgnoreCase)
            ? ("clean","历史包与已发布副本摘要一致") : ("keep","发布副本摘要不符");
    }
}
