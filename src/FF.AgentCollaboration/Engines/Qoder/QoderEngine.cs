using System.Text.Json;
using System.Text.Json.Nodes;
using System.Diagnostics;
using System.Text;
using FF.AgentCollaboration.Infrastructure.Processes;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Engines;

internal sealed class QoderEngine(string cwd) : ConfiguredTerminalEngine
{
    protected override string ModeOption => "--permission-mode";
    protected override string QuotaGuide => "在 Qoder CLI 输入 /usage 可看套餐、到期日，以及套餐积分和加购积分的已用量与总量。";
    internal override async Task<EngineQuota> ReadQuota(CancellationToken ct)
    {
        var start=HostCommand.Resolve(EngineExecutable.FindExecutable("qoder"),
            ["--print","--output-format","stream-json","--input-format","stream-json","--no-session-persistence"]);
        start.WorkingDirectory=cwd;
        start.RedirectStandardInput=start.RedirectStandardOutput=start.RedirectStandardError=true;
        start.StandardInputEncoding=new UTF8Encoding(false);
        start.StandardOutputEncoding=Encoding.UTF8;
        using var process=Process.Start(start)!;
        process.BeginErrorReadLine();
        try
        {
            async Task<JsonNode?> Control(string type)
            {
                string id=Guid.NewGuid().ToString("N");
                var request=new {type="control_request",request_id=id,request=new {type,subtype=type}};
                await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request).AsMemory(),ct);
                await process.StandardInput.FlushAsync(ct);
                while(await process.StandardOutput.ReadLineAsync(ct) is string line)
                {
                    if (!line.StartsWith('{')) continue;
                    var packet=JsonNode.Parse(line);
                    if ((string?)packet?["type"]=="control_response" && packet["response"] is JsonObject envelope &&
                        (string?)envelope["request_id"]==id)
                        return (string?)envelope["subtype"]=="success" ? envelope["response"] : null;
                }
                return null;
            }
            if(await Control("initialize")==null) return SubscriptionQuota.Missing(QuotaGuide);
            var reply=await Control("get_usage_info");
            return ParseUsage(reply?["usage"]);
        }
        finally { if (!process.HasExited) process.Kill(entireProcessTree:true); }
    }

    internal static EngineQuota ParseUsage(JsonNode? usage)
    {
        var rows=new List<ModelQuotaBucket>();
        foreach(var (key,label) in new[]{("userQuota","套餐积分"),("addOnQuota","加购积分"),("orgResourcePackage","组织共享额度")})
        {
            if (usage?[key] is not JsonObject row) continue;
            decimal? amount=SubscriptionQuota.Number(row["remaining"]), percent=SubscriptionQuota.Remaining(row["percentage"]);
            if (amount==null && percent==null) continue;
            rows.Add(new("Qoder",label,percent,amount,null,label,(string?)row["unit"]));
        }
        return SubscriptionQuota.Result(rows,"Qoder 未返回账号套餐或积分，终端可用 /usage 核对。");
    }
    internal override EngineCapabilities Capabilities => new("审批权限",
        [new("default", "需要审批"), new("auto", "自动审批"), new("accept_edits", "自动接受编辑"), new("plan", "计划")],
        ["new", "resume", "fork", "archive", "restore"], NativeArchive:false, Efforts:false);

    internal override async Task<EngineAccount> Account(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("QODER_PERSONAL_ACCESS_TOKEN"))) return new("configured");
        var (code, output) = await EngineAuthentication.Command("qoder", cwd, ["status", "--output", "json"], ct);
        if (code != 0) return new("unknown");
        return new((bool?)JsonNode.Parse(output)?["logged_in"] switch { true => "authenticated", false => "signed-out", null => "unknown" });
    }

    internal override async Task<IReadOnlyList<ModelChoice>> ListModels(CancellationToken ct)
    {
        var (code, output) = await EngineAuthentication.Command("qoder", cwd, ["--list-models"], ct);
        if (code != 0) throw new WorkbenchError("无法读取此账号的 Qoder 模型列表");
        var ids = output.Split(['\r','\n'], StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim())
            .SkipWhile(line => line != "MODEL").Skip(1)
            .Where(id => id.Length > 0 && char.IsAsciiLetterOrDigit(id[0]) && id.All(c => char.IsAsciiLetterOrDigit(c) || "._:/-".Contains(c)));
        return ids.Distinct().Select(id => new ModelChoice(id, id, id == "auto", [])).ToArray();
    }

    internal override async Task<IReadOnlyList<HistorySession>> ListSessions(CancellationToken ct, bool archived)
    {
        using var rpc = new RpcPipe(EngineExecutable.FindExecutable("qoder"), ["--acp"], cwd, null);
        using var stop = ct.Register(rpc.Abort);
        await rpc.Request("initialize", new { protocolVersion = 1, clientCapabilities = new { } }, ct);
        var sessions = new List<HistorySession>();
        string? cursor = null;
        do
        {
            var page = await rpc.Request("session/list", new { cwd, cursor }, ct);
            foreach (var item in page["sessions"]?.AsArray() ?? [])
                if ((string?)item?["sessionId"] is { } id && ValidSessionId(id) &&
                    (string?)item["cwd"] is { } project && Path.IsPathFullyQualified(project) && ProjectFolders.Same(project, cwd))
                    sessions.Add(new(id, (string?)item["title"] ?? id, project, (string?)item["updatedAt"]));
            cursor = (string?)page["nextCursor"];
        } while (!string.IsNullOrEmpty(cursor));
        return sessions;
    }

    internal override List<string> NativeArguments(AgentWindow window, EngineMcp mcp, string? newTitle, string? forkSource)
    {
        var args = SessionArguments(window, newTitle != null, forkSource, null);
        if (newTitle != null) args.AddRange(["--name", newTitle]);
        // Qoder 的 --mcp-config 接收文件路径；授权只由当前进程环境提供。
        string file = Path.Combine(Plugins.PluginLayout.Under(mcp.Root, "mcp"), window.Id, "qoder-mcp.json");
        TopicArchive.CheckPath(file);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var server = new { command = mcp.Command, args = mcp.Arguments, env = new { FF_P0_WINDOW_GRANT = "${FF_P0_WINDOW_GRANT}" } };
        TopicArchive.Publish(file, JsonSerializer.Serialize(new { mcpServers = mcp.Servers("qoder",server) }), overwrite:true);
        args.AddRange(["--mcp-config", file, "--settings", """{"ui":{"terminalBuffer":false,"useAlternateBuffer":false}}"""]);
        return args;
    }

    internal bool HasTranscript(string session)
    {
        if (!ValidSessionId(session)) return false;
        var home = Environment.GetEnvironmentVariable("QODER_CONFIG_DIR") ??
            Path.Combine(Environment.GetEnvironmentVariable("USERPROFILE") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".qoder");
        var projects = Path.Combine(home, "projects");
        return Directory.Exists(projects) && Directory.EnumerateDirectories(projects)
            .Any(dir => !File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint) && File.Exists(Path.Combine(dir, session + ".jsonl")));
    }
}
