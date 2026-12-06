namespace FF.AgentCollaboration.Shared;

internal static class WindowsFileNames
{
    internal static bool IsDeviceName(string name)
    {
        string stem=name.Split('.',2)[0].TrimEnd().ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            stem.Length==4 && (stem.StartsWith("COM",StringComparison.Ordinal) || stem.StartsWith("LPT",StringComparison.Ordinal)) &&
            "0123456789¹²³".Contains(stem[3]);
    }
}
