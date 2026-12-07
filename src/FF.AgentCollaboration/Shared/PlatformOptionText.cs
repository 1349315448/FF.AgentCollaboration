using System.Text.Json;
using System.Text.RegularExpressions;

namespace FF.AgentCollaboration.Shared;

internal static class PlatformOptionText
{
    private static readonly Regex CredentialFragment=new(
        @"\b(?:sk-|ghp_|github_pat_|xox[baprs]-)[\w-]{12,}|\beyJ[\w-]+\.[\w-]+\.[\w-]+",
        RegexOptions.CultureInvariant|RegexOptions.IgnoreCase);

    internal static bool ValidId(string? value,bool model=false)
    {
        if (value==null) return true;
        if (value.Length is 0 or >240 || !string.Equals(value,Redact(value),StringComparison.Ordinal)) return false;
        if (!model || value[0]!='[') return Token(value);
        // ACP can encode a provider/model pair as one selectable option ID.
        try
        {
            return JsonSerializer.Deserialize<string[]>(value) is [string provider,string id] && Token(provider) && Token(id) &&
                provider==Redact(provider) && id==Redact(id);
        }
        catch (JsonException) { return false; }
    }

    private static bool Token(string value) => value.Length>0 && value[0]!='-' &&
        value.All(c=>char.IsLetterOrDigit(c) || "._:/-()+@#".Contains(c)) && !value.Contains("://",StringComparison.Ordinal);

    internal static string Redact(string text) => CredentialFragment.Replace(DiagnosticText.EngineMessage(text),"[已隐藏]");
}
