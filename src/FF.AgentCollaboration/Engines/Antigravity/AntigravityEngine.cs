using System.Text.Json;
using System.Text.RegularExpressions;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Windows;

namespace FF.AgentCollaboration.Engines;

internal sealed class AntigravityEngine(string cwd) : Engine
{
    private const string Name = "antigravity";
    private static readonly Regex ModelLine = new(@"^(?<id>[a-z0-9]+(?:[._-][a-z0-9]+)+)(?:[ \t]+(?<label>.+))?$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    internal static string? FindExecutable()
    {
        string local = Environment.GetEnvironmentVariable("LOCALAPPDATA") ??
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string installed = Path.Combine(local, "agy", "bin", "agy.exe");
        return Path.IsPathFullyQualified(installed) && File.Exists(installed) ? installed : WindowsCommand.Dependency("agy.exe");
    }

    internal override EngineCapabilities Capabilities { get; } = new("审批权限",
        [new("auto", "自动审批"), new("accept-edits", "自动接受编辑"), new("plan", "计划模式"),
         new("skip-permissions", "完全放行（原生终端）")], ["new", "resume"], NativeArchive: false, Efforts: true);
    internal override bool CreatesSessionBeforeLaunch => false;
    internal override bool SupportsDedicatedReader => false;
    internal override string[] LoginArguments => [];

    internal override async Task<EngineAccount> Account(CancellationToken ct)
    {
        var (code, output) = await EngineAuthentication.Command(Name, cwd, ["models"], ct);
        if (output.Contains("Please sign in to view available models", StringComparison.OrdinalIgnoreCase))
            return new("signed-out");
        return new(code == 0 && Models(output).Any() ? "authenticated" : "unknown");
    }

    internal override async Task<IReadOnlyList<ModelChoice>> ListModels(CancellationToken ct)
    {
        try
        {
            var models = await StandardAcpDriver.ListModels(Name, cwd, ct);
            if (models.Count > 0) return models;
        }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            error is WorkbenchError or EngineRpcError or IOException or JsonException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // 旧版 CLI 或最小测试夹具未提供 ACP configOptions 时回退到 CLI 输出。
        }
        var (code, output) = await EngineAuthentication.Command(Name, cwd, ["models"], ct);
        if (code != 0) throw new WorkbenchError("无法读取 Antigravity 模型，请在原生终端用 /model 查看");
        return Models(output).DistinctBy(model => model.Id, StringComparer.Ordinal).ToArray();
    }

    private static IEnumerable<ModelChoice> Models(string output)
    {
        foreach (string line in output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var match = ModelLine.Match(line);
            if (!match.Success || match.Groups["id"].Length > 160) continue;
            string id = match.Groups["id"].Value;
            yield return new(id, match.Groups["label"].Success ? match.Groups["label"].Value : id, false, []);
        }
    }

    internal override Task<EngineQuota> ReadQuota(CancellationToken ct) => AntigravityQuota.Read(cwd, ct);

    internal override async Task<IReadOnlyList<HistorySession>> ListSessions(CancellationToken ct, bool archived)
    {
        if (archived) return [];
        using var rpc = new RpcPipe(EngineExecutable.FindExecutable(Name), ["acp"], cwd, null);
        using var cancel = ct.Register(rpc.Abort);
        await rpc.Request("initialize", new { protocolVersion = 1, clientCapabilities = new { } }, ct);
        var sessions = new Dictionary<string,HistorySession>();
        var cursors = new HashSet<string>();
        string project = ProjectFolders.NativeSpelling(cwd);
        string? cursor = null;
        do
        {
            var page = await rpc.Request("session/list", new { cwd, cursor }, ct);
            foreach (var row in page["sessions"]?.AsArray() ?? [])
            {
                if ((string?)row?["sessionId"] is not string id || !Guid.TryParseExact(id,"D",out _) ||
                    (string?)row["cwd"] is not string folder || !Path.IsPathFullyQualified(folder) ||
                    !ProjectFolders.Same(ProjectFolders.NativeSpelling(folder), project)) continue;
                sessions[id] = new(id,(string?)row["title"] ?? id,cwd,(string?)row["updatedAt"]);
            }
            cursor = (string?)page["nextCursor"];
        } while (!string.IsNullOrEmpty(cursor) && cursors.Add(cursor));
        return sessions.Values.ToArray();
    }
    internal override Task ChangeHistory(string id, string action, CancellationToken ct) =>
        throw new WorkbenchError("请在 Antigravity 终端使用 /resume 管理会话");

    internal override List<string> NativeArguments(AgentWindow window, EngineMcp mcp, string? newTitle, string? forkSource)
    {
        var args = new List<string>();
        if (window.Session != null) args.AddRange(["--conversation", window.Session]);
        if (window.Model is { } model) args.AddRange(["--model", model]);
        if (window.Effort is { } effort) args.AddRange(["--effort", effort]);
        if (window.Mode == "strict")
            args.AddRange(["--settings", """{"toolPermission":"strict"}"""]);
        else if (window.Mode == "skip-permissions")
            args.Add("--dangerously-skip-permissions");
        else if (window.Mode is { } mode)
            args.AddRange(["--mode", mode]);
        return args;
    }

    internal override Task<TerminalLaunch> PrepareTerminal(AgentWindow window, EngineMcp mcp, string? newTitle,
        string? forkSource, bool reopening, CancellationToken ct)
    {
        if (NativeMcpInventory.Reserved(Name, cwd).Contains("ff_collab"))
            throw new WorkbenchError("Antigravity 原生配置已有 ff_collab，请移除同名配置后打开终端");

        string overlay = Path.Combine(mcp.Root, "engine-profiles", window.Id, "antigravity");
        string config = Path.Combine(overlay, ".agents", "mcp_config.json");
        TopicArchive.CheckPath(config);
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        // The bridge inherits this ConPTY process's grant. The workspace overlay holds only its command.
        var servers = new { ff_collab = new { command = mcp.Command, args = mcp.Arguments } };
        TopicArchive.Publish(config, JsonSerializer.Serialize(new { mcpServers = servers }), overwrite: true);
        string hookFile = Path.Combine(overlay, ".agents", "hooks.json");
        TopicArchive.CheckPath(hookFile);
        string ShellVariable(string name) => OperatingSystem.IsWindows() ? $"\"%{name}%\"" : $"\"${name}\"";
        var env = new Dictionary<string,string> { ["FF_AGY_WORKBENCH_ROOT"] = mcp.Root, ["FF_AGY_HOOK_HOST"] = mcp.Command };
        string command = ShellVariable("FF_AGY_HOOK_HOST");
        if (Path.GetFileNameWithoutExtension(mcp.Command).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
        {
            env["FF_AGY_HOOK_DLL"] = typeof(AntigravityEngine).Assembly.Location;
            command += " " + ShellVariable("FF_AGY_HOOK_DLL");
        }
        var capture = new[] { new { type = "command", command = command + " agy-session-hook" } };
        var hooks = new Dictionary<string,object> { ["ff-workbench-session"] = new { SessionStart = capture, PreInvocation = capture } };
        TopicArchive.Publish(hookFile, JsonSerializer.Serialize(hooks), overwrite:true);
        var args = NativeArguments(window, mcp, newTitle, forkSource);
        args.AddRange(["--add-dir", overlay]);
        return Task.FromResult(new TerminalLaunch(args, env));
    }

    internal static async Task<int> CaptureSession()
    {
        string? root = Environment.GetEnvironmentVariable("FF_AGY_WORKBENCH_ROOT");
        string? grant = Environment.GetEnvironmentVariable("FF_P0_WINDOW_GRANT");
        if (!Path.IsPathFullyQualified(root ?? "") || string.IsNullOrEmpty(grant)) return 1;
        try
        {
            using var data = await JsonDocument.ParseAsync(Console.OpenStandardInput());
            var payload = data.RootElement;
            if (!payload.TryGetProperty("hookEventName", out var kind) || kind.GetString() is not ("SessionStart" or "PreInvocation") ||
                !payload.TryGetProperty("conversationId",out var id) || !Guid.TryParseExact(id.GetString(),"D",out var session)) return 1;
            using var db = new Infrastructure.Storage.WorkbenchStore(root!);
            if (!db.BindAntigravitySession(grant,session.ToString("D"))) return 1;
            Console.WriteLine("{}");
            return 0;
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or WorkbenchError) { return 1; }
    }
}
