namespace FF.AgentCollaboration.Domain;

internal static class EngineNames
{
    internal static string Require(string? name) => Supports(name)
        ? name! : throw new WorkbenchError("请选择受支持的引擎");

    internal const string CodeBuddy = "codebuddy";
    internal static readonly string[] All = ["codex", "copilot", "claude", CodeBuddy, "traecli", "zcode", "qwen", "qoder", "cursor", "opencode", "antigravity", "dsh", "minimax"];
    internal static bool Supports(string? name) => Array.IndexOf(All, name) >= 0;
    internal static bool SupportsImmediateReceive(string engine) => engine != CodeBuddy;
}
