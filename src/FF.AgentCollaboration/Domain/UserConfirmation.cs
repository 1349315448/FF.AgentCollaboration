using System.Text.Json.Serialization;

namespace FF.AgentCollaboration.Domain;

internal sealed record ConfirmationField(string Label, string Value, bool? Code = null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? Role=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? StepTool=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? Focus=null);
internal sealed record PluginOperation(string Tool,string? BatchKey,bool Review,string? ProjectFile);
internal sealed record ConfirmationChoice(string Id, string Label, string? Style = null);

internal sealed record UserConfirmationRequest(string? Kind, string? Title, string? Summary,
    string? Details = null, string? ConfirmLabel = null, string? RejectLabel = null,
    string? Command = null, string? WorkingDirectory = null, string? RiskNote = null,
    string? PayloadPath = null, string? ExpectedSha256 = null, string? Version = null,
    string? KeyName = null, string? PublicKeyPath = null, string? TrustAnchorSha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ConfirmationField[]? Fields = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ConfirmationChoice[]? Choices = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SecretName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SecretScope = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SecretKind = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ScheduleRequest? Schedule = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PluginPath = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PluginId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? DeleteData = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TargetWindowId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PluginConfirmation? Plugin = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RequestId = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanRemember { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PluginOperation? Operation { get; init; }
    // 旧签名卡不必迁移。显示项始终取自实际用于签名的参数。
    internal UserConfirmationRequest WithDisplayFields()
    {
        if (Kind != "release_sign") return this;
        var fields = new List<ConfirmationField>();
        if (Version != null) fields.Add(new("版本", Version));
        fields.AddRange([
            new("待签文件", PayloadPath!),
            new("文件 SHA-256", ExpectedSha256!, true),
            new("公钥指纹", TrustAnchorSha256!, true),
            new("CNG 密钥", KeyName!)
        ]);
        if (Fields != null)
        {
            var labels=fields.Select(field=>field.Label).ToHashSet(StringComparer.Ordinal);
            fields.AddRange(Fields.Where(field=>!labels.Contains(field.Label)));
        }
        return this with { Fields = [..fields] };
    }
}

internal sealed record UserConfirmation(string Id, string Topic, string Requester, string Name, string Project,
    UserConfirmationRequest Request, string Status, UserConfirmationResult? Result, bool CanDecide = false)
{
    internal const string PluginRequester="workbench-plugin";
}

internal sealed record UserConfirmationResult(string Summary, int? ExitCode = null, string? Output = null,
    string? ManifestPath = null, string? ManifestSha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ChoiceId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SecretMetadata? Secret = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ScheduleCreated? Schedule = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PluginConfirmationResult? Plugin = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Resolution = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? StepStatuses = null);

internal sealed record UserConfirmationDecision(string? Decision, string? ChoiceId = null,bool Remember=false)
{
    internal ConfirmationChoice? Resolve(UserConfirmationRequest request)
    {
        if (request.Choices is {Length: > 0} choices)
        {
            if (Decision is null or "choose" && choices.FirstOrDefault(choice=>choice.Id==ChoiceId) is { } selected)
                return selected;
            throw new WorkbenchError("请选择卡片上列出的选项");
        }
        if (ChoiceId != null || Decision is not ("confirm" or "reject"))
            throw new WorkbenchError("请选择确认或拒绝");
        return null;
    }
}
