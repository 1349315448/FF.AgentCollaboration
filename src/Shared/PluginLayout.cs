namespace FF.AgentCollaboration.Plugins;

internal static class PluginLayout
{
    internal static string Under(string root, string category) => Path.Combine(root, "plugins", category);

    internal static string? WebRtcExecutable()
    {
        string root = AppContext.BaseDirectory;
        string name = OperatingSystem.IsWindows() ? "FF.AgentCollaboration.WebRtc.exe" : "FF.AgentCollaboration.WebRtc";
        string bundled = Path.Combine(Under(root, "webrtc"), name);
        if (File.Exists(bundled)) return bundled;
        string legacy = Path.Combine(root, name);
        return File.Exists(legacy) ? legacy : null;
    }
}
