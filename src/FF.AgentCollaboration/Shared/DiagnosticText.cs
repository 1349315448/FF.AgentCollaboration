using System.Collections;
using System.Text.RegularExpressions;

namespace FF.AgentCollaboration.Shared;

internal static class DiagnosticText
{
    private static readonly Regex PrivateKey=new(
        @"-----BEGIN (?<label>(?:[A-Z0-9_-]+ )*PRIVATE KEY(?: BLOCK)?)-----[\s\S]*?(?:-----END \k<label>-----|\z)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SecretName=new("(token|secret|password|credential|api[_-]?key|grant)",RegexOptions.IgnoreCase);
    // Keep the escaped quote at the original depth. A pair of JSON backslashes before it can also be part of the value.
    private const string EscapedQuoteEnd="""(?(unicode)(?:(?:\k<slashes>){4})*|(?:(?:\\\k<slashes>){2})*)\k<delimiter>""";
    private static readonly Regex CredentialValue=new(
        $$"""
        (?<prefix>(?:\b|(?<=\\u002[27]))(?:ff_(?:[a-z0-9_]*_)?(?:grant|token|key)|x-lx-service-key|[\w-]*api[_ -]?key|authorization|x-ff-window-grant|[\w-]*password|[\w-]*secret|[\w-]*(?:access|refresh)[_ -]?token|token|credential|client[_ -]?secret)(?:\\*["']|\\+u002[27])?[ \t]*[:=][ \t]*)
        (?<value>
            (?<delimiter>(?<slashes>\\+)(?:["']|(?<unicode>u002[27])))(?:(?!{{EscapedQuoteEnd}})(?>\\+["']?|[^\\\r\n]))*(?:{{EscapedQuoteEnd}}|(?=\r?\n|\z))
          | "(?:\\[^\r\n]|[^"\\\r\n])*(?:"|\\?(?=\r?\n|\z))
          | '(?:\\[^\r\n]|[^'\\\r\n])*(?:'|\\?(?=\r?\n|\z))
          | \[已隐藏\]
          | (?:bearer[ \t]+|basic[ \t]+)?[^\s,;}\]"']+
        )
        """, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace);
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
        text=CredentialValue.Replace(text,static match =>
        {
            string delimiter=match.Groups["delimiter"].Value;
            char first=match.Groups["value"].ValueSpan[0];
            if (first is '"' or '\'') delimiter=first.ToString();
            return match.Groups["prefix"].Value+delimiter+"[已隐藏]"+delimiter;
        });
        return new string(text.Where(c=>!char.IsControl(c) || c is '\n' or '\t').ToArray());
    }
}
