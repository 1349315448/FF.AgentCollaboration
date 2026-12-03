using FF.AgentCollaboration.Infrastructure.Processes;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Engines;

internal sealed class QwenEngine(string cwd) : ConfiguredTerminalEngine
{
    protected override string ModeOption => "--approval-mode";
    internal override string[] LoginArguments => ["--chat-recording=false"];
    internal override IReadOnlyDictionary<string, string> LoginEnvironment => new Dictionary<string, string> { ["NO_COLOR"] = "" };
    internal override async Task<EngineAccount> Account(CancellationToken ct)
    {
        string? reportedSource = null;
        using var rpc = new RpcPipe(EngineExecutable.FindExecutable("qwen"), ["--acp"], cwd, null);
        using var stop = ct.Register(rpc.Abort);
        await rpc.Request("initialize", new { protocolVersion = 1, clientCapabilities = new { } }, ct);
        try
        {
            var check = await rpc.Request("qwen/status/workspace/preflight", new { }, ct);
            var cell = (check["cells"] as JsonArray)?.FirstOrDefault(c => (string?)c?["kind"] == "auth");
            if ((string?)cell?["status"] == "ok" && cell?["detail"]?["hasToken"]?.ToJsonString() == "true") return new("configured");
            if ((string?)cell?["status"] == "warning") return new("signed-out");
            if ((string?)cell?["status"] != "unknown") return new("unknown");
            reportedSource = (string?)cell?["detail"]?["source"];
            if (reportedSource is not ("qwen-oauth" or "qwen-subscription")) return new("unknown");
        }
        catch (EngineRpcError error) when (error.Code == -32601) { /* 旧版没有工作区预检。 */ }
        // 旧版和原生不提供状态的 OAuth 按所选来源读取，不向模型发送测试请求。
        var home = Path.Combine(Environment.GetEnvironmentVariable("USERPROFILE") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".qwen");
        var settings = EngineAuthentication.Settings(Path.Combine(home, "settings.json"));
        var auth = settings?["security"]?["auth"];
        string? type = reportedSource ?? (string?)auth?["selectedType"];
        string? nativeKey = type switch {
            null or "openai" or "openai-responses" => "OPENAI_API_KEY", "anthropic" => "ANTHROPIC_API_KEY",
            "gemini" => "GEMINI_API_KEY", "vertex-ai" => "GOOGLE_API_KEY", _ => null };
        string? model = (string?)settings?["model"]?["name"];
        var providers = type == null ? null : settings?["modelProviders"]?[type] as JsonArray;
        var active = providers?.FirstOrDefault(item => model != null && (string?)item?["id"] == model);
        var key = (string?)active?["envKey"] ?? nativeKey;
        if (reportedSource == null && (EngineAuthentication.HasKey(settings, key) || (nativeKey != null && !string.IsNullOrWhiteSpace((string?)auth?["apiKey"]))))
            return new("configured");
        if (type is null or "qwen-subscription" or "qwen-oauth")
        {
            var credentials = EngineAuthentication.Settings(Path.Combine(home, type == "qwen-subscription" ? "subscription_credentials.json" : "oauth_creds.json"));
            if (!string.IsNullOrWhiteSpace((string?)credentials?["refresh_token"]) ||
                (!string.IsNullOrWhiteSpace((string?)credentials?["access_token"]) && (long?)credentials?["expiry_date"] > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
                return new("configured");
        }
        return new(type == "vertex-ai" ? "unknown" : "signed-out");
    }
    internal override string ApprovalKeys => "\t"; // Windows 原生空输入行用 Tab 切换审批模式。

    // 仅当千问实际运行数据根下当前工作目录的 chats 目录存在同名 0 字节会话文件时，才确认该会话从未产生首轮记录；
    // 无法确认运行数据根或存在非空/归档记录时一律保守返回 false，保留原会话绑定。
    internal static bool IsConfirmedEmptySession(string cwd, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(cwd) || !Guid.TryParse(sessionId, out _)) return false;
        try
        {
            string full = Path.GetFullPath(cwd);
            string? runtimeBase = ResolveRuntimeBaseDir(full);
            if (string.IsNullOrEmpty(runtimeBase)) return false;
            string normalized = OperatingSystem.IsWindows() ? full.ToLowerInvariant() : full;
            var slug = new StringBuilder(normalized.Length);
            foreach (char c in normalized)
                slug.Append((c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9') ? c : '-');
            string projectDir = Path.Combine(runtimeBase, "projects", slug.ToString());
            string expected = sessionId + ".jsonl";
            string archivedDir = Path.Combine(projectDir, "archived");
            if (Directory.Exists(archivedDir) && Directory.EnumerateFiles(archivedDir, "*.jsonl")
                .Any(path => Path.GetFileName(path).Equals(expected, StringComparison.OrdinalIgnoreCase)))
                return false;
            string chatsDir = Path.Combine(projectDir, "chats");
            if (!Directory.Exists(chatsDir)) return false;
            string? match = Directory.EnumerateFiles(chatsDir, "*.jsonl")
                .FirstOrDefault(path => Path.GetFileName(path).Equals(expected, StringComparison.OrdinalIgnoreCase));
            if (match == null) return false;
            var info = new FileInfo(match);
            return info.Exists && info.Length == 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            return false;
        }
    }

    private static string? ResolveRuntimeBaseDir(string cwd)
    {
        string home = Environment.GetEnvironmentVariable("USERPROFILE")
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home)) return null;

        string? ExpandConfiguredPath(string? raw, string baseDir)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string trimmed = raw.Trim();
            if (trimmed == "~") return home;
            if (trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith("~\\", StringComparison.Ordinal))
                return Path.GetFullPath(Path.Combine(home, trimmed[2..].TrimStart('/', '\\')));
            return Path.GetFullPath(trimmed, baseDir);
        }

        // 1. QWEN_RUNTIME_DIR 环境变量优先级最高
        if (Environment.GetEnvironmentVariable("QWEN_RUNTIME_DIR") is { Length: > 0 } envRuntime)
            return ExpandConfiguredPath(envRuntime, cwd);

        // 2. 解析 QWEN_HOME，并检查所有可能被千问 loader 读取的 .env（含显式 QWEN_HOME/.env、用户目录与工作区向上链）
        bool hasEnvHome = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("QWEN_HOME"));
        string qwenHome = hasEnvHome
            ? ExpandConfiguredPath(Environment.GetEnvironmentVariable("QWEN_HOME"), cwd) ?? ""
            : Path.Combine(home, ".qwen");
        if (qwenHome.Length == 0) return null;

        var envCandidates = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
        {
            Path.Combine(qwenHome, ".env"),
            Path.Combine(home, ".qwen", ".env"),
            Path.Combine(home, ".env")
        };
        for (string? dir = cwd; !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
        {
            envCandidates.Add(Path.Combine(dir, ".qwen", ".env"));
            envCandidates.Add(Path.Combine(dir, ".env"));
        }
        foreach (string envFile in envCandidates)
        {
            if (!File.Exists(envFile)) continue;
            foreach (string rawLine in File.ReadLines(envFile))
            {
                string line = rawLine.TrimStart('﻿').Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                // 保守拦截：非注释行中凡以任意 dotenv 语法（大小写、=、: 等）提及 QWEN_RUNTIME_DIR（或未显式设 QWEN_HOME 时提及 QWEN_HOME）即保留原会话 ID。
                if (line.Contains("QWEN_RUNTIME_DIR", StringComparison.OrdinalIgnoreCase) ||
                    (!hasEnvHome && line.Contains("QWEN_HOME", StringComparison.OrdinalIgnoreCase)))
                    return null;
            }
        }

        // 3. 按 Qwen 0.28.7 真实四层合并顺序解析 advanced.runtimeOutputDir：
        //    system-defaults -> user -> trusted workspace -> system settings（系统设置优先级最高）。
        //    任一层解析失败或工作区设置了 runtimeOutputDir 且未被系统设置覆盖（无法确认工作区信任决定）时，保守返回 null。
        string defaultSystemSettings = OperatingSystem.IsMacOS()
            ? "/Library/Application Support/QwenCode/settings.json"
            : OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "qwen-code", "settings.json")
                : "/etc/qwen-code/settings.json";
        string systemSettingsPath = Path.GetFullPath(
            Environment.GetEnvironmentVariable("QWEN_CODE_SYSTEM_SETTINGS_PATH") ?? defaultSystemSettings,
            cwd);
        string systemDefaultsPath = Path.GetFullPath(
            Environment.GetEnvironmentVariable("QWEN_CODE_SYSTEM_DEFAULTS_PATH")
                ?? Path.Combine(Path.GetDirectoryName(systemSettingsPath)!, "system-defaults.json"),
            cwd);
        string userSettingsPath = Path.Combine(qwenHome, "settings.json");
        string workspaceSettingsPath = Path.Combine(cwd, ".qwen", "settings.json");

        static string? ReadRuntimeOutputDir(string path)
        {
            if (!File.Exists(path)) return null;
            var node = JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return node?["advanced"]?["runtimeOutputDir"] is JsonValue val && val.TryGetValue<string>(out var dir) && !string.IsNullOrWhiteSpace(dir)
                ? dir : null;
        }

        string? systemDefaultsDir = ReadRuntimeOutputDir(systemDefaultsPath);
        string? userDir = ReadRuntimeOutputDir(userSettingsPath);
        string? workspaceDir = ReadRuntimeOutputDir(workspaceSettingsPath);
        string? systemDir = ReadRuntimeOutputDir(systemSettingsPath);

        if (systemDir != null) return ExpandConfiguredPath(systemDir, cwd);
        if (workspaceDir != null) return null; // 工作区是否受千问信任由千问内部决定，无法无歧义确认时保守保留原会话绑定。
        string? effectiveDir = userDir ?? systemDefaultsDir;
        if (effectiveDir != null) return ExpandConfiguredPath(effectiveDir, cwd);
        return qwenHome;
    }
    protected override string QuotaGuide => "按登录方式查看百炼 Coding Plan 或 QwenCloud Token Plan 控制台。Token Plan 区分套餐与加购点数。终端 /stats（部分版本也支持 /usage）显示本机使用统计。";
    internal override async Task<EngineQuota> ReadQuota(CancellationToken ct)
    {
        var executable = OperatingSystem.IsWindows()
            ? Infrastructure.Windows.WindowsCommand.Dependency("bl.exe", "bl.cmd")
            : HostCommand.OnUnixPath("bl");
        if (executable == null) return SubscriptionQuota.Missing(QuotaGuide, "unconfigured");
        var help = await EngineAuthentication.RunCommand(executable, cwd, ["usage", "--help"], ct);
        var plans = new[] { "coding-plan", "token-plan" }.Where(plan =>
            help.Code == 0 && help.Output.Contains(plan, StringComparison.Ordinal)).ToArray();
        var reports = await Task.WhenAll(plans.Select(async plan =>
        {
            var report = await EngineAuthentication.RunCommand(executable, cwd, ["usage", plan, "--output", "json"], ct);
            if (report.Code == 0)
                try { return SubscriptionQuota.BailianWindows(plan, JsonNode.Parse(report.Output)); }
                catch (JsonException) { /* 非 JSON 登录提示不属于额度。 */ }
            return [];
        }));
        return SubscriptionQuota.Result(reports.SelectMany(rows => rows).ToList(),
            "当前百炼 CLI 登录未返回套餐额度。" + QuotaGuide);
    }
    internal override EngineCapabilities Capabilities => new("审批模式",
        [new("default", "默认审批"), new("plan", "计划"), new("auto-edit", "自动编辑")],
        ["new", "resume", "archive", "restore"], NativeArchive: false, Models: true, Efforts: true);
    internal override async Task<IReadOnlyList<ModelChoice>> ListModels(CancellationToken ct)
    {
        try { return await StandardAcpDriver.ListModels("qwen", cwd, ct); }
        catch (Exception error) when (error is IOException or EngineRpcError or WorkbenchError or OperationCanceledException) { return []; }
    }

    internal override async Task<IReadOnlyList<HistorySession>> ListSessions(CancellationToken ct, bool archived)
    {
        string help = await Output(["--help"], ct);
        if (!help.Split('\n').Any(line => line.TrimStart().StartsWith("qwen sessions ", StringComparison.Ordinal)))
            return await AcpSessions(ct).ToListAsync(ct);
        var active = (await Records(["sessions", "ps", "--json"], ct))
            .Select(row => (string?)row["sessionId"]).ToHashSet();
        var sessions = new List<HistorySession>();
        foreach (var row in await Records(["sessions", "list", "--json", "--limit", "1000"], ct))
        {
            string? id = (string?)row["sessionId"], project = (string?)row["cwd"];
            if (!Guid.TryParse(id, out _) || project == null || !ProjectFolders.Same(project, cwd)) continue;
            string title = (string?)row["customTitle"] ?? (string?)row["prompt"] ?? id!;
            sessions.Add(new(id!, title, cwd, row["startTime"]?.ToString()) { MayBeInUse = active.Contains(id) });
        }
        return sessions;
    }

    internal override async Task<TerminalLaunch> PrepareTerminal(AgentWindow window, EngineMcp mcp, string? newTitle,
        string? forkSource, bool reopening, CancellationToken ct)
    {
        string help = await Output(["--help"], ct);
        bool nativeMcp = help.Contains("--mcp-config", StringComparison.Ordinal);
        // 旧版的自动档只允许编辑。不能以 YOLO 代替缺失的风险审核功能。
        var approvalHelp = System.Text.RegularExpressions.Regex.Match(help, @"(?m)^\s*--approval-mode\b[^\r\n]*(?:\r?\n(?!\s*-)[^\r\n]*)*").Value;
        if (window.Approval == "auto" && !System.Text.RegularExpressions.Regex.IsMatch(approvalHelp, """["']auto["']"""))
            window = window with { Mode = "auto-edit" };
        // 两代 CLI 在首轮落盘前关闭后都无法 --resume。重开空窗格时仍沿用原 ID。
        bool fresh = newTitle != null || (reopening && !await AcpSessions(ct).AnyAsync(s => s.Id == window.Session, ct));
        var args = SessionArguments(window, fresh, forkSource, nativeMcp ? mcp : null);
        return new TerminalLaunch(args, nativeMcp ? ScrollEnvironment(mcp.Root) : LegacyMcpEnvironment(window.Id, mcp));
    }

    // 网页终端用 xterm 的真实回滚缓冲区；用户或管理员显式配置的 Qwen 渲染选项优先。
    private IReadOnlyDictionary<string, string>? ScrollEnvironment(string root)
    {
        const string key = "QWEN_CODE_SYSTEM_DEFAULTS_PATH";
        var system = Environment.GetEnvironmentVariable("QWEN_CODE_SYSTEM_SETTINGS_PATH") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "qwen-code", "settings.json");
        if (Environment.GetEnvironmentVariable(key) != null ||
            File.Exists(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(system, cwd))!, "system-defaults.json"))) return null;
        var path = Path.Combine(root, "engine-profiles", "qwen-terminal-defaults.json");
        TopicArchive.CheckPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        TopicArchive.Publish(path, """{"ui":{"useTerminalBuffer":false}}""", overwrite: true);
        return new Dictionary<string, string> { [key] = path };
    }

    private IReadOnlyDictionary<string, string> LegacyMcpEnvironment(string windowId, EngineMcp mcp)
    {
        const string systemKey = "QWEN_CODE_SYSTEM_SETTINGS_PATH", defaultsKey = "QWEN_CODE_SYSTEM_DEFAULTS_PATH";
        string PathSetting(string key, string fallback) => Path.GetFullPath(Environment.GetEnvironmentVariable(key) ?? fallback, cwd);
        string system = PathSetting(systemKey, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "qwen-code", "settings.json"));
        string defaults = PathSetting(defaultsKey, Path.Combine(Path.GetDirectoryName(system)!, "system-defaults.json"));
        // 只占用空配置层，个人配置和管理员已有的两个配置文件都不改写、不复制。
        string path = Path.Combine(Plugins.PluginLayout.Under(mcp.Root, "mcp"), windowId, "qwen-mcp.json");
        // Qwen 0.14's no-color theme has an empty gradient and crashes its interactive welcome screen.
        var environment = new Dictionary<string, string> { ["NO_COLOR"] = "" };
        if (!File.Exists(system))
        {
            environment[systemKey] = path;
            environment[defaultsKey] = defaults;
        }
        else if (!File.Exists(defaults)) environment[defaultsKey] = path;
        else throw new WorkbenchError("此版本千问的两层系统配置均已使用，请升级到支持 --mcp-config 的 Qwen Code");
        TopicArchive.CheckPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var server = new { command = mcp.Command, args = mcp.Arguments,
            env = new { FF_P0_WINDOW_GRANT = "${FF_P0_WINDOW_GRANT}" } };
        TopicArchive.Publish(path, JsonSerializer.Serialize(new { ui = new { useTerminalBuffer = false }, mcpServers = mcp.Servers("qwen",server) }), overwrite: true);
        return environment;
    }

    private async IAsyncEnumerable<HistorySession> AcpSessions([EnumeratorCancellation] CancellationToken ct)
    {
        using var rpc = new RpcPipe(EngineExecutable.FindExecutable("qwen"), ["--acp"], cwd, null);
        await rpc.Request("initialize", new { protocolVersion = 1, clientCapabilities = new { } }, ct);
        string? cursor = null;
        do
        {
            object query = cursor == null ? new { cwd } : new { cwd, cursor };
            var page = await rpc.Request("session/list", query, ct);
            foreach (var item in page["sessions"]!.AsArray())
            {
                if ((string?)item?["sessionId"] is { } id && Guid.TryParse(id, out _) &&
                    (string?)item["cwd"] is { } project && ProjectFolders.Same(project, cwd))
                    yield return new(id, (string?)item["title"] ?? id, project, (string?)item["updatedAt"]);
            }
            cursor = (string?)page["nextCursor"];
        } while (!string.IsNullOrEmpty(cursor));
    }

    private async Task<List<JsonNode>> Records(string[] arguments, CancellationToken ct)
    {
        var records = new List<JsonNode>();
        foreach (var line in (await Output(arguments, ct)).Split('\n'))
            if (!string.IsNullOrWhiteSpace(line) && JsonNode.Parse(line) is JsonObject row) records.Add(row);
        return records;
    }

    private async Task<string> Output(string[] arguments, CancellationToken ct)
    {
        var start = HostCommand.Resolve(EngineExecutable.FindExecutable("qwen"), arguments);
        start.WorkingDirectory = cwd;
        start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.StandardOutputEncoding = Encoding.UTF8;
        using var process = Process.Start(start) ?? throw new WorkbenchError("无法启动千问 CLI");
        process.BeginErrorReadLine();
        try
        {
            string output = await process.StandardOutput.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            if (process.ExitCode != 0) throw new WorkbenchError("千问 CLI 未能运行，请检查该版本需要的 Node.js 和启动入口");
            return output;
        }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }
}
