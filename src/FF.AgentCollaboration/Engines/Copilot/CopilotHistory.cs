using System.Diagnostics;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace FF.AgentCollaboration.Engines;

internal static class CopilotHistory
{
    private static string SessionState => Path.Combine(Environment.GetEnvironmentVariable("COPILOT_HOME") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".copilot"), "session-state");
    private static readonly EnumerationOptions Entries = new() { AttributesToSkip = FileAttributes.ReparsePoint };

    private static IEnumerable<int> WriterProcesses(string directory)
    {
        foreach (var marker in Directory.EnumerateFiles(directory, "inuse.*", Entries))
        {
            var parts = Path.GetFileName(marker).Split('.');
            if (parts.Length == 3 && parts[2] is ("lock" or "hold") && int.TryParse(parts[1], out int pid) && pid > 0)
                yield return pid;
        }
    }

    internal static bool HasWriter(string id)
    {
        foreach (int pid in WriterProcesses(Path.Combine(SessionState, id)))
        {
            try
            {
                using var writer = Process.GetProcessById(pid);
                if (!writer.HasExited) return true;
            }
            catch (ArgumentException) { }
        }
        return false;
    }

    internal static HistorySession? SwitchedSession(string project, string? current, Func<int, bool> ownsProcess)
    {
        try
        {
            string root = SessionState;
            if (!Directory.Exists(root)) return null;
            TopicArchive.CheckPath(root);
            string? active = null;
            foreach (string directory in Directory.EnumerateDirectories(root, "*", Entries))
            {
                if (!Guid.TryParseExact(Path.GetFileName(directory), "D", out _) || !WriterProcesses(directory).Any(ownsProcess)) continue;
                // Copilot can briefly hold both locks during a switch. Wait for an unambiguous owner.
                if (active != null) return null;
                active = directory;
            }
            if (active == null) return null;
            string id = Path.GetFileName(active);
            if (string.Equals(id, current, StringComparison.OrdinalIgnoreCase)) return null;
            string workspace = Path.Combine(active, "workspace.yaml");
            using var guard = WorkspaceDirectoryGuard.Open(active);
            using var stream = guard.Read(workspace, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > 64 * 1024) return null;
            using var reader = new StreamReader(stream);
            var yaml = new YamlStream();
            yaml.Load(reader);
            if (yaml.Documents.Count != 1 || yaml.Documents[0].RootNode is not YamlMappingNode map) return null;
            string? Value(string key) => map.Children.TryGetValue(new YamlScalarNode(key), out var value) &&
                value is YamlScalarNode scalar ? scalar.Value : null;
            if (Value("cwd") is not { } folder || !Path.IsPathFullyQualified(folder) || !ProjectFolders.Same(project, folder)) return null;
            if (Value("id") is { } metadataId && !string.Equals(id, metadataId, StringComparison.OrdinalIgnoreCase)) return null;
            return new HistorySession(id, Value("name") ?? Value("summary") ?? id, project, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or WorkbenchError or YamlException or ArgumentException)
        {
            // Native files may disappear or be rewritten while Copilot switches. The next observation can retry.
            return null;
        }
    }
}
