using System.Diagnostics;
using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Engines;

internal static class CodeBuddyHistory
{
    internal static HistorySession? Read(string file, string project, CancellationToken ct)
    {
        string id = Path.GetFileNameWithoutExtension(file);
        if (!Guid.TryParseExact(id, "D", out _)) return null;
        TopicArchive.CheckPath(file);
        bool matches = false;
        string? title = null, preview = null;
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var record = JsonDocument.Parse(line);
                var item = record.RootElement;
                if (item.ValueKind != JsonValueKind.Object) continue;
                string? Field(string key) => item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                if (Field("sessionId") is string session && session != id) continue;
                if (Field("cwd") is string cwd && Path.IsPathFullyQualified(cwd) && ProjectFolders.Same(Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd)), project)) matches = true;
                title = Field("customTitle") ?? title ?? Field("aiTitle") ?? Field("summary");
                if (preview == null && Field("type") == "user" && item.TryGetProperty("message", out var msg) &&
                    msg.ValueKind == JsonValueKind.Object && msg.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                    preview = content.GetString();
            }
            catch (JsonException) { /* 活动会话的末行可能尚未写完。 */ }
        }
        return matches ? new(id, title ?? (preview is { Length: > 0 } ? preview[..Math.Min(100, preview.Length)] : id), project,
            File.GetLastWriteTimeUtc(file).ToString("O")) : null;
    }

    internal static HashSet<string> ActiveSessions(string home)
    {
        string directory = Path.Combine(home, "sessions");
        var active = new HashSet<string>(StringComparer.Ordinal);
        if (!Directory.Exists(directory)) return active;
        foreach (string file in Directory.EnumerateFiles(directory, "*.json"))
        {
            if (!int.TryParse(Path.GetFileNameWithoutExtension(file), out int pid)) continue;
            try
            {
                using var info = JsonDocument.Parse(File.ReadAllText(file));
                if (!info.RootElement.TryGetProperty("sessionId", out var session) || session.ValueKind != JsonValueKind.String || session.GetString() is not { } id) continue;
                using var process = Process.GetProcessById(pid);
                if (!process.HasExited) active.Add(id);
            }
            catch (ArgumentException) { }
            catch (FileNotFoundException) { }
            catch (JsonException) { }
        }
        return active;
    }

}
