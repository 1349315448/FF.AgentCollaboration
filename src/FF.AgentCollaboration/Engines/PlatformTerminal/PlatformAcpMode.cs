using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Engines;

internal static class PlatformAcpMode
{
    internal const string LaunchVariable = "FF_PLATFORM_ACP_MODE";

    internal static bool CanNegotiate(string engine, string? mode) => engine switch
    {
        "antigravity" => mode is "plan" or "accept-edits" or "auto",
        "codebuddy" => mode is "plan" or "acceptEdits",
        "qwen" => mode is "plan" or "auto-edit",
        "qoder" => mode is "plan" or "accept_edits" or "auto",
        _ => false
    };

    internal static async Task<JsonNode?> Apply(IPlatformTerminalDriver driver, string session, JsonNode binding, string mode, CancellationToken ct)
    {
        var config = binding["configOptions"] as JsonArray;
        var option = config?.FirstOrDefault(o => (string?)o?["category"] == "mode" || (string?)o?["id"] == "mode");
        if (option?["id"] is JsonValue key && option["options"] is JsonArray choices &&
            choices.Any(c => (string?)c?["value"] == mode))
        {
            if ((string?)option["currentValue"] == mode) return config;
            var result = await driver.Request("session/set_config_option", new { sessionId = session, configId = (string)key!, value = mode }, ct);
            var updated = result["configOptions"] as JsonArray;
            if (updated?.Any(o => (string?)o?["id"] == (string)key! && (string?)o?["currentValue"] == mode) == true)
                return updated;
        }
        else if (binding["modes"] is JsonObject modes && modes["availableModes"] is JsonArray legacy &&
            legacy.Any(m => (string?)m?["id"] == mode))
        {
            if ((string?)modes["currentModeId"] != mode)
                await driver.Request("session/set_mode", new { sessionId = session, modeId = mode }, ct);
            return config;
        }
        throw new WorkbenchError($"引擎未确认运行模式 {mode}");
    }
}
