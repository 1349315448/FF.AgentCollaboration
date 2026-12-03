using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Engines;

internal static class CopilotAcpMode
{
    internal const string LaunchVariable = "FF_PLATFORM_COPILOT_MODE";
    internal const string Unsupported = "Copilot 未确认 Autopilot 模式及独立审批设置";

    internal static async Task<JsonNode> ApplyAutopilot(IPlatformTerminalDriver driver, string session, JsonNode binding, CancellationToken ct)
    {
        static JsonNode? Option(JsonNode? config, string key) =>
            (config as JsonArray)?.FirstOrDefault(o => (string?)o?["id"] == key);
        static bool Offers(JsonNode? option, string value) =>
            option?["options"] is JsonArray values && values.Any(o => (string?)o?["value"] == value);

        Task<JsonNode> Select(string key, string value) => driver.Request("session/set_config_option",
            new { sessionId = session, configId = key, value }, ct);

        const string fullId = "https://agentclientprotocol.com/protocol/session-modes#autopilot";
        var config = binding["configOptions"];
        var mode = Option(config, "mode");
        string autopilot = Offers(mode, fullId) ? fullId : "autopilot";
        if (!Offers(mode, autopilot) || !Offers(Option(config, "allow_all"), "off"))
            throw new WorkbenchError(Unsupported);

        if ((string?)mode?["currentValue"] != autopilot)
            config = (await Select("mode", autopilot))["configOptions"];
        // Copilot 会在进入 Autopilot 时同时打开 allow_all。接收首条消息前恢复独立审批。
        if ((string?)Option(config, "allow_all")?["currentValue"] != "off")
            config = (await Select("allow_all", "off"))["configOptions"];
        if ((string?)Option(config, "mode")?["currentValue"] != autopilot ||
            (string?)Option(config, "allow_all")?["currentValue"] != "off")
            throw new WorkbenchError(Unsupported);
        return config!;
    }
}
