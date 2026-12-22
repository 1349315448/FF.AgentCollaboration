using System.Text.RegularExpressions;

namespace FF.AgentCollaboration.Domain;

internal sealed record SecretMetadata(string Id, string Name, string? ProjectPath, string? Description, string Revision,
    string Kind = "text", string? FileName = null, string? ContentType = null, long? ByteSize = null, bool Plain = false)
{
    public string Scope => ProjectPath is null ? "global" : "project";
}

internal sealed record SecretWrite(string? Name, string? Scope, string? ProjectPath, string? Description, string? Value,
    string? Revision = null, string? Kind = null, bool? Plain = null);
internal sealed record SecretPermissions(bool AllowSecretManage, bool AllowSecretAccess);
internal sealed record SecretCardDecision(string? Decision, string? Value);

internal readonly record struct SecretBinding(string Alias,string Kind);

internal static partial class SecretReference
{
    internal const int ValueLimit = 16384;
    internal const int FileLimit = 2 * 1024 * 1024;

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    internal static string Name(string? name) => name != null && NamePattern().IsMatch(name)
        ? name : throw new WorkbenchError("密钥名限 1–64 位字母、数字、下划线和短横线");

    internal static bool IsReference(string? value) => value?.Contains("${secret", StringComparison.OrdinalIgnoreCase) == true;

    internal static string Kind(string? kind) => kind switch
    {
        null or "text" => "text",
        "file" => "file",
        _ => throw new WorkbenchError("请选择文本或文件密钥")
    };

    internal static SecretBinding Parse(string value)
    {
        if (value.EndsWith('}'))
        {
            if(value.StartsWith("${secret:",StringComparison.Ordinal)) return new(Name(value[9..^1]),"text");
            if(value.StartsWith("${secretFile:",StringComparison.Ordinal)) return new(Name(value[13..^1]),"file");
        }
        throw new WorkbenchError("请在 stdio 环境变量中使用完整的 ${secret:密钥名} 或 ${secretFile:密钥名}");
    }
}
