using System.Reflection;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Engines;

internal static partial class PlatformTerminalHost
{
    internal static string DefaultMode(string engine) => engine == "cursor" ? "native" : "platform";
    internal static bool SupportsNativeTerminal(string engine) => engine is not ("dsh" or MiniMaxEngine.Id);
    internal static EngineCapabilities Capabilities(string engine,EngineCapabilities profile) => profile with {
        SupportsPlatformTerminal = engine != "cursor", SupportsNativeTerminal = SupportsNativeTerminal(engine),
        DefaultTerminalMode = DefaultMode(engine), PlatformTerminalNote = engine switch {
            "dsh" => "DeepSeek Harness 通过平台终端运行。",
            MiniMaxEngine.Id => "MiniMax Code 通过 ACP 平台终端运行。",
            "cursor" => "此引擎仅提供原生终端。",
            "claude" => "通过 Claude stream-json 运行，可切回原生终端。",
            _ => "使用已安装引擎的结构化协议。版本不兼容时可使用原生终端。"
        }
    };
    internal static string? Preference(string engine,string? mode) => mode switch {
        null => null,
        "platform" when engine!="cursor" => mode,
        "native" when SupportsNativeTerminal(engine) => mode,
        _ => throw new WorkbenchError("当前引擎不支持所选终端类型")
    };

    private static readonly ConcurrentDictionary<string,(string Path,DateTime Updated,long Length,DateTime Expires)> ProtocolProbes = new();
    internal static void InvalidateProbe(string engine) => ProtocolProbes.TryRemove(engine,out _);

    internal static async Task<string?> Probe(AgentWindow window,CancellationToken ct)
    {
        bool codexPolicy=window.Engine is "codex" or "traecli" && window.Mode is "never" or "on-request";
        bool copilotAutopilot = window.Engine == "copilot" && window.Mode == "autopilot";
        bool claudeMode=window.Engine=="claude" && window.Mode is "acceptEdits" or "plan";
        if (!codexPolicy && !copilotAutopilot && !claudeMode && !PlatformAcpMode.CanNegotiate(window.Engine, window.Mode) &&
            window.Mode is not (null or "default" or "agent" or "ask"))
            return $"{window.Engine} 的 {window.Mode} 运行模式需要原生终端。";
        using var boot=CancellationTokenSource.CreateLinkedTokenSource(ct);
        // OpenCode initializes its local catalog on a cold profile before replying to initialize.
        boot.CancelAfter(TimeSpan.FromSeconds(window.Engine switch { "opencode" => 45, "qwen" => 25, _ => 12 }));
        try
        {
            var executable = new FileInfo(EngineExecutable.FindExecutable(window.Engine));
            var updated = executable.LastWriteTimeUtc;
            var length = executable.Length;
            if (ProtocolProbes.TryGetValue(window.Engine,out var probe) && probe.Path==executable.FullName &&
                probe.Updated==updated && probe.Length==length && probe.Expires>DateTime.UtcNow)
                return null;
            if (window.Engine=="claude") await ClaudeRpcDriver.Probe(window.Project,boot.Token);
            else using (await ConnectDriver(window.Engine,window.Project,null,boot.Token)) { }
            ProtocolProbes[window.Engine]=(executable.FullName,updated,length,DateTime.UtcNow.AddMinutes(5));
            return null;
        }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            error is EngineRpcError or IOException or JsonException or OperationCanceledException or WorkbenchError)
        {
            InvalidateProbe(window.Engine);
            return SupportsNativeTerminal(window.Engine) ? "当前 CLI 未能完成平台终端协议握手，已使用原生终端。" :
                "当前 CLI 未能完成平台终端协议握手，请在设置中检查已安装版本。";
        }
    }

    private static Task<IPlatformTerminalDriver> ConnectDriver(string engine,string cwd,string? session,CancellationToken ct) =>
        engine switch {
            "codex" or "traecli"=>CodexRpcDriver.Open(engine,cwd,ct),
            "zcode"=>ZCodeRpcDriver.Open(cwd,ct),
            "claude"=>Task.FromResult<IPlatformTerminalDriver>(new ClaudeRpcDriver(cwd)),
            _=>StandardAcpDriver.Open(engine,cwd,session,ct)
        };

    internal static TerminalLaunch Launch(AgentWindow window,EngineMcp mcp,Engine engine)
    {
        var env=new Dictionary<string,string>(engine.TerminalEnvironment(window,mcp) ?? new Dictionary<string,string>());
        if (window.Engine=="copilot") env[CopilotAcpMode.LaunchVariable]=window.Mode ?? "";
        env[PlatformAcpMode.LaunchVariable] = (window.Approval == null || window.Engine == MiniMaxEngine.Id) &&
            PlatformAcpMode.CanNegotiate(window.Engine, window.Mode)
            ? window.Mode! : "";
        if (window.Engine is not ("codex" or "traecli" or "zcode" or "claude"))
        {
            var servers=JsonSerializer.Serialize(McpConfig.AcpServers(mcp,window.Project));
            if (OperatingSystem.IsWindows() && servers.Length>=32_767)
                throw new WorkbenchError("平台终端 MCP 配置超过 Windows 环境变量长度限制");
            env[DeepSeekEngine.McpLaunchEnvironment]=servers;
        }
        if (window.Engine=="claude")
            env[ClaudeRpcDriver.OptionsVariable]=JsonSerializer.Serialize(ClaudeEngine.SessionOptions(window,mcp));
        if (window.Engine is "codex" or "traecli")
        {
            List<string> overrides=[];
            McpConfig.AppendCodex(overrides,mcp,includeBridge:true);
            var policy=window.Approval switch {"ask"=>"on-request","auto"=>"never",_=>window.Mode};
            if (policy is "on-request" or "never") overrides.AddRange(["-c","approval_policy="+JsonSerializer.Serialize(policy)]);
            env["FF_PLATFORM_RPC_ARGS"]=JsonSerializer.Serialize(overrides);
        }
        env["FF_DSH_WORKBENCH_ROOT"]=mcp.Root;
        env["FF_DSH_MODEL"]=window.Model ?? "";
        env["FF_DSH_EFFORT"]=window.Effort ?? "";
        env[DeepSeekEngine.ApprovalEnvironment]=window.Approval ?? "ask";
        List<string> args=["platform-terminal",window.Engine,window.Session ?? "-"];
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath)!.Equals("dotnet",StringComparison.OrdinalIgnoreCase))
            args.Insert(0,Assembly.GetExecutingAssembly().Location);
        return new TerminalLaunch(args,env) { NativeInbox=true };
    }
}
