using System.Text;

namespace FF.AgentCollaboration.Domain;

/// <summary>会话标题状态后缀的幂等格式化。</summary>
internal static class SessionTitles
{
    internal const string ActiveSuffix = "-使用中";
    internal const string ArchivedSuffix = "-已归档";
    private const int MaxLength = 120;

    internal static string StripStatus(string? title)
    {
        string value = (title ?? "").Trim();
        while (true)
        {
            if (value.EndsWith(ActiveSuffix, StringComparison.Ordinal))
                value = value[..^ActiveSuffix.Length].TrimEnd();
            else if (value.EndsWith(ArchivedSuffix, StringComparison.Ordinal))
                value = value[..^ArchivedSuffix.Length].TrimEnd();
            else break;
        }
        return value;
    }

    internal static string WithStatus(string? title, bool active, string fallback)
    {
        string suffix = active ? ActiveSuffix : ArchivedSuffix;
        string raw = Normalize(StripStatus(title));
        if (raw.Length == 0) raw = Normalize(StripStatus(fallback));
        if (raw.Length == 0) raw = "会话";
        int maxBase = MaxLength - suffix.Length;
        if (raw.Length > maxBase)
        {
            int cut = maxBase;
            if (cut > 0 && char.IsHighSurrogate(raw[cut - 1])) cut--;
            raw = raw[..cut].TrimEnd();
        }
        return raw + suffix;
    }

    private static string Normalize(string input)
    {
        if (input.Length == 0) return "";
        var builder = new StringBuilder(input.Length);
        bool pendingSpace = false;
        foreach (char ch in input)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }
            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }
            builder.Append(ch);
        }
        return builder.ToString().Trim();
    }
}
