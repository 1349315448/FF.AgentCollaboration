using System.Reflection;

namespace FF.AgentCollaboration.Engines;

internal sealed record EngineMode(string Id, string Label);
// 原生启动模式与工具审批在 Copilot 中相互独立。其他引擎通过其模式参数选择策略。
internal sealed record StartupApproval(string Ask, string Auto, string Description)
{
    // Legacy ask and auto both permit the engine to ask for an out-of-sandbox operation.
    internal static string? CodexPolicy(string? approval,string? mode=null) => approval switch
    {
        "auto" or "ask" => "on-request",
        "never" => "never",
        _ => mode
    };
    internal static StartupApproval? For(string engine) => engine switch
    {
        "codex" or "traecli" => new("on-request", "on-request", "沙箱内自动执行，越界或提权时询问。需要授权时照常输出工作台确认卡。"),
        "copilot" => new("default", "--allow-all-tools", "允许工具自动运行，保留路径、URL 和组织策略的限制。"),
        "codebuddy" or "qoder" => new("default", "auto", "使用 CLI 的自动审批策略，高风险操作仍可能被阻止或要求确认。"),
        "qwen" => new("default", "auto", "使用千问自动审批策略；仅支持旧模式的版本会自动接受编辑，其他操作仍需确认。"),
        "zcode" => new("build", "yolo", "YOLO 模式自动批准工具操作，包括写文件和执行命令。"),
        "cursor" => new("default", "--force", "Cursor 自动放行命令，显式禁止的命令仍会被拒绝。"),
        "dsh" => new("ask", "auto", "自动批准 DeepSeek Harness（dsh）请求的工具与命令执行权限。"),
        MiniMaxEngine.Id => new("default", "auto", "使用 MiniMax Code 的 Auto 模式。该引擎要求显式确认的操作仍会提示。"),
        "antigravity" => new("strict", "auto", OperatingSystem.IsWindows() && !OperatingSystem.IsWindowsVersionAtLeast(10,0,26100)
            ? "这台 Windows 低于 11 24H2。原生 Antigravity 缺少 Auto 所需的终端沙箱，将回退到默认审批。"
            : "原生 Auto 自动处理编辑和安全命令。终端沙箱不可用或账号不支持 Auto 时，CLI 会退回默认审批。"),
        "opencode" => null,
        _ => throw new ArgumentOutOfRangeException(nameof(engine))
    };
}
internal sealed record EngineCapabilities(string ModeLabel, EngineMode[] Modes, string[] SessionActions,
    bool NativeArchive, bool Models = true, bool Efforts = true)
{
    public bool SupportsPlatformTerminal { get; init; }
    public bool SupportsNativeTerminal { get; init; } = true;
    public bool SupportsAutoContinuation { get; init; } = true;
    public string DefaultTerminalMode { get; init; } = "native";
    public string? PlatformTerminalNote { get; init; }
    public StartupApproval? StartupApproval { get; init; }
    internal bool Allows(string action) => Array.IndexOf(SessionActions, action) >= 0;
}

internal sealed record NativeSession(string Id, string? Model);
internal sealed record ModelChoice(string Id, string Name, bool IsDefault, string[] Efforts);
internal sealed record HistorySession(string Id, string Name, string Project, string? UpdatedAt)
{
    public bool MayBeInUse { get; init; }
    public bool NativeInUse { get; init; }
}
internal sealed record QuotaWindow(decimal UsedPercent, decimal RemainingPercent, int? WindowDurationMins, long? ResetsAt);
internal sealed record QuotaCredits(string? Balance, bool Unlimited);
internal sealed record ModelQuotaBucket(string Group, string Name, decimal? RemainingPercent, decimal? RemainingAmount, long? ResetsAt,
    string? Window = null, string? Unit = null);
internal sealed record EngineQuota(bool Supported, string? Message, QuotaWindow? Primary = null,
    QuotaWindow? Secondary = null, QuotaCredits? Credits = null, DateTimeOffset? CheckedAt = null, bool Unlimited = false)
{
    public IReadOnlyList<ModelQuotaBucket>? Buckets { get; init; }
    public string Status { get; init; } = Supported ? (Unlimited ? "unlimited" : "available") : "unavailable";
}
internal sealed record EngineMcp(string Root, string Verb, string Grant, string[] Tools, int? NotifyPort = null)
{
    internal IReadOnlyList<FF.AgentCollaboration.Domain.ManagedMcp> Managed { get; init; } = [];
    internal string? ExtraSkillRoot { get; init; }
    internal string Command => Environment.ProcessPath!;
    internal string[] Arguments
    {
        get
        {
            string[] args = Path.GetFileNameWithoutExtension(Command).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                ? [Assembly.GetExecutingAssembly().Location, Verb, Root] : [Verb, Root];
            return NotifyPort is int port ? [.. args, "--notify-port", port.ToString()] : args;
        }
    }
}
