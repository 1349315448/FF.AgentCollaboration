using System.Text.Json.Nodes;

namespace FF.AgentCollaboration.Engines;

// Protocol adapters supply the original user-facing fields. The pane owns presentation.
internal sealed record EngineProtocolError(string? Text, string? Code = null)
{
    internal static string? Field(JsonNode? node) =>
        node is JsonValue scalar && scalar.TryGetValue<string>(out var value) ? value : null;

    internal static EngineProtocolError? Read(JsonNode? node) => node switch
    {
        JsonObject fields => new(Field(fields["message"]), Field(fields["code"]) ?? Number(fields["code"])),
        JsonValue => new(Field(node)),
        _ => null
    };

    internal static string? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<int>(out int code) ? code.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
}

internal sealed record EngineErrorNotice(EngineProtocolError Error, bool TurnScoped, bool WillRetry = false);
