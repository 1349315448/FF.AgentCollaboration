using System.Collections;
using System.Text.RegularExpressions;

namespace FF.AgentCollaboration.Shared;

internal static class DiagnosticText
{
    private static readonly Regex PrivateKey=new(
        @"-----BEGIN (?<label>(?:[A-Z0-9_-]+ )*PRIVATE KEY(?: BLOCK)?)-----[\s\S]*?(?:-----END \k<label>-----|\z)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SecretName=new("(token|secret|password|credential|api[_-]?key|grant)",RegexOptions.IgnoreCase);
    private static readonly Regex CredentialValue=new(
        """(?i)(?<key>\b(?:[\w-]*api[_ -]?key|authorization|x-ff-window-grant|[\w-]*password|[\w-]*secret|[\w-]*(?:access|refresh)[_ -]?token|token|credential|client[_ -]?secret)["']?)[ \t]*[:=][ \t]*(?:"[^"\r\n]*"|'[^'\r\n]*'|(?:bearer[ \t]+|basic[ \t]+)?[^\s,;}]+)""");
    private static readonly Regex TerminalEscape=new(@"\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)|\x1b\[[0-?]*[ -/]*[@-~]");

    internal static string HideKnownSecrets(string text)
    {
        text=PrivateKey.Replace(text,"[私钥已隐藏]");
        foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
            if (variable.Key is string key && variable.Value is string {Length:>=6} value && SecretName.IsMatch(key))
                text=text.Replace(value,"[已隐藏]",StringComparison.Ordinal);
        return text;
    }

    internal static string EngineMessage(string text)
    {
        text=TerminalEscape.Replace(text,"");
        text=HideKnownSecrets(text);
        text=CredentialValue.Replace(text,"${key}=[已隐藏]");
        return new string(text.Where(c=>!char.IsControl(c) || c is '\n' or '\t').ToArray());
    }
}
