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
        "qwen" => mode is "plan" or "auto-edit" or "auto",
        "qoder" => mode is "plan" or "accept_edits" or "auto",
        MiniMaxEngine.Id => mode is "default" or "plan",
        _ => false
    };

    internal static async Task<(JsonNode? Config, JsonObject? LegacyModes)> SyncQwenApproval(
        IPlatformTerminalDriver driver, string session, JsonNode? configNode, JsonObject? legacyModes, bool autoApprove, CancellationToken ct)
    {
        string desired = autoApprove ? "auto" : "default";
        var config = configNode as JsonArray;
        var option = config?.FirstOrDefault(o => (string?)o?["category"] == "mode" || (string?)o?["id"] == "mode");
        if (option?["id"] is JsonValue key && option["options"] is JsonArray choices)
        {
            string? current = (string?)option["currentValue"];
            if (current == desired) return (config, legacyModes);
            if (choices.Any(c => (string?)c?["value"] == desired))
            {
                var result=await driver.Request("session/set_config_option", new { sessionId = session, configId = (string)key!, value = desired }, ct);
                var updated = result["configOptions"] as JsonArray;
                var updatedOpt = updated?.FirstOrDefault(o => (string?)o?["id"] == (string)key! || (string?)o?["category"] == "mode");
                string? actual = (string?)updatedOpt?["currentValue"];
                if (actual != desired)
                    throw new WorkbenchError($"千问未确认切换审批模式（目标 {desired}，当前仍为 {actual ?? current ?? "未知"}）");
                return (updated, legacyModes);
            }
            if (!autoApprove && current is not (null or "default" or "plan"))
                throw new WorkbenchError($"千问当前处于 {current} 模式且未提供 default 选项，无法切换为询问审批");
            return (config, legacyModes);
        }
        if (legacyModes?["availableModes"] is JsonArray legacy)
        {
            string? current = (string?)legacyModes["currentModeId"];
            if (current == desired) return (config, legacyModes);
            if (legacy.Any(m => (string?)m?["id"] == desired))
            {
                await driver.Request("session/set_mode", new { sessionId = session, modeId = desired }, ct);
                var updatedModes = (JsonObject)legacyModes.DeepClone();
                updatedModes["currentModeId"] = desired;
                return (config, updatedModes);
            }
            if (!autoApprove && current is not (null or "default" or "plan"))
                throw new WorkbenchError($"千问当前处于 {current} 模式且未提供 default 选项，无法切换为询问审批");
        }
        return (config, legacyModes);
    }

    internal static Task<JsonNode?> SyncMiniMaxApproval(IPlatformTerminalDriver driver, string session, JsonNode? config,
        bool auto, CancellationToken ct) =>
        Apply(driver, session, new JsonObject { ["configOptions"] = config?.DeepClone() },
            auto ? "auto" : "default", ct, configId: "permissionMode");

    internal static async Task<JsonNode?> Apply(IPlatformTerminalDriver driver, string session, JsonNode binding, string mode,
        CancellationToken ct, string configId = "mode")
    {
        var config = binding["configOptions"] as JsonArray;
        var option = config?.FirstOrDefault(o => (string?)o?["id"] == configId ||
            configId == "mode" && (string?)o?["category"] == "mode");
        if (option?["id"] is JsonValue key && option["options"] is JsonArray choices &&
            choices.Any(c => (string?)c?["value"] == mode))
        {
            if ((string?)option["currentValue"] == mode) return config;
            var result = await driver.Request("session/set_config_option", new { sessionId = session, configId = (string)key!, value = mode }, ct);
            var updated = result["configOptions"] as JsonArray;
            if (updated?.Any(o => (string?)o?["id"] == (string)key! && (string?)o?["currentValue"] == mode) == true)
                return updated;
        }
        else if (configId == "mode" && binding["modes"] is JsonObject modes && modes["availableModes"] is JsonArray legacy &&
            legacy.Any(m => (string?)m?["id"] == mode))
        {
            if ((string?)modes["currentModeId"] != mode)
                await driver.Request("session/set_mode", new { sessionId = session, modeId = mode }, ct);
            return config;
        }
        throw new WorkbenchError($"引擎未确认运行模式 {mode}");
    }
}
