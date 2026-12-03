using System.Diagnostics;
using System.Text;
using System.Text.Json;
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

    internal static string? SessionModel(string id, ref (string? Session,long Size,long Modified) seen)
    {
        if (!Guid.TryParseExact(id,"D",out _)) return null;
        string folder=Path.Combine(SessionState,id), path=Path.Combine(folder,"events.jsonl");
        var file=new FileInfo(path);
        if (!file.Exists) return null;
        var stamp=(id,file.Length,file.LastWriteTimeUtc.Ticks);
        if (stamp==seen) return null;
        TopicArchive.CheckPath(path);
        using var stream=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        WorkspaceDirectoryGuard.VerifyFile(stream.SafeFileHandle,path);
        // The native log's directory is scoped to this session. Read bounded recent events, without retaining message bodies.
        const int limit=256*1024;
        bool truncated=stream.Length>limit;
        if (truncated) stream.Seek(-limit,SeekOrigin.End);
        var bytes=new byte[Math.Min(stream.Length,limit)];
        int count=stream.ReadAtLeast(bytes,bytes.Length,throwOnEndOfStream:false);
        var lines=Encoding.UTF8.GetString(bytes,0,count).Split('\n');
        for(int i=lines.Length-1;i>=(truncated?1:0);i--)
        {
            var line=lines[i];
            if (!(line.Contains("session.model_change",StringComparison.Ordinal) || line.Contains("session.start",StringComparison.Ordinal))) continue;
            try
            {
                using var doc=JsonDocument.Parse(line);
                var root=doc.RootElement;
                if (!root.TryGetProperty("type",out var type) || !root.TryGetProperty("data",out var data) || data.ValueKind!=JsonValueKind.Object) continue;
                string? field=type.GetString() switch {
                    "session.model_change"=>"newModel",
                    "session.start" when data.TryGetProperty("sessionId",out var sid) && sid.GetString()==id=>"selectedModel", _=>null };
                if (field!=null && data.TryGetProperty(field,out var model) && model.ValueKind==JsonValueKind.String)
                {
                    seen=stamp;
                    return model.GetString();
                }
            }
            catch (JsonException) { /* An in-progress final line may be incomplete. */ }
        }
        seen=stamp;
        return null;
    }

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
