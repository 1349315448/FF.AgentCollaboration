using System.Text.Json.Serialization;

namespace FF.AgentCollaboration.Domain;

internal sealed record PluginCommandPreview(string Name,string Command,string[] Args);

internal sealed record PluginConfirmation(string Id,string? Revision,string? Sha256=null,
    PluginCommandPreview[]? Commands=null,string[]? MissingSecrets=null,string[]? MissingEnv=null)
{
    internal static bool Handles(string? kind) => kind is "plugin_install" or "plugin_uninstall" or "plugin_grant";
}

internal sealed record PluginConfirmationResult(string Id,string Name,string Version,
    [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? TargetWindowId=null,
    [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] bool? Ready=null,
    [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string[]? MissingSecrets=null,
    [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string[]? MissingEnv=null,
    [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] bool? DeleteData=null);
