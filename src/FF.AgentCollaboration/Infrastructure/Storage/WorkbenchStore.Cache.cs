using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal readonly record struct WorkbenchCacheTotals(int Files, int Directories, long Bytes, int Skipped);

internal sealed partial class WorkbenchStore
{
    private static readonly HashSet<string> StagedChatUploads = new(ProjectFolders.Comparer);

    // 群聊附件先写盘再提交消息。登记从创建文件前持续到消息提交或失败清理结束。
    private sealed class ChatUploadReservation(string directory) : IDisposable
    {
        private readonly string path = Reserve(directory);

        private static string Reserve(string path)
        {
            path = Path.GetFullPath(path);
            lock (StagedChatUploads) StagedChatUploads.Add(path);
            return path;
        }

        public void Dispose()
        {
            lock (StagedChatUploads) StagedChatUploads.Remove(path);
        }
    }

    internal WorkbenchCacheTotals CacheStats() => ReadSnapshot(() => ScanCache(remove: false));

    internal WorkbenchCacheTotals CleanCache()
    {
        WorkbenchCacheTotals totals = default;
        // 扫描和删除使用同一写事务。核对引用后，其他连接不能提交新引用。
        Atomic(() => totals = ScanCache(remove: true));
        return totals;
    }

    private WorkbenchCacheTotals ScanCache(bool remove)
    {
        lock (StagedChatUploads)
        {
            string handoffs = Path.TrimEndingDirectorySeparator(Path.GetFullPath(CurrentHandoffs()));
            var references = ReadCacheReferences(handoffs);
            var protectedPaths = Read("SELECT folder FROM topics WHERE folder IS NOT NULL", row => row.GetString(0));
            protectedPaths.Add(ArchiveRoot);
            var projects = Read("SELECT project FROM topics UNION SELECT project FROM windows", row => row.GetString(0));
            protectedPaths.AddRange(projects.Concat(ProjectList().Paths).Select(project => Path.Combine(project, "output")));

            var sweep = new CacheSweep(references, protectedPaths.Where(Path.IsPathFullyQualified).Select(Path.GetFullPath).ToArray(), remove);
            sweep.Scan(handoffs, uploads: false);
            sweep.Scan(Path.GetFullPath(ChatUploadsRoot), uploads: true);
            return sweep.Totals;
        }
    }

    private HashSet<string> ReadCacheReferences(string handoffs)
    {
        var references = new HashSet<string>(ProjectFolders.Comparer);
        var documents = Read("""
            SELECT DISTINCT document, coalesce(document_ref,id) FROM inbox WHERE document=1 OR document_ref IS NOT NULL
            """, row => (Managed: row.GetBoolean(0), Reference: row.GetString(1)));
        foreach (var document in documents)
            Add(document.Managed ? DocumentPath(handoffs, document.Reference) : document.Reference, null);

        foreach (var (json, project) in Read("""
            SELECT i.files,t.project FROM inbox i LEFT JOIN topics t ON t.id=i.topic_id WHERE i.files<>'[]'
            UNION SELECT files,project FROM chat_post WHERE files<>'[]'
            """, row => (row.GetString(0), Optional(row, 1))))
        {
            // 如果旧库的附件引用已损坏，停止本次扫描，避免错删。
            try
            {
                foreach (string path in JsonSerializer.Deserialize<string[]>(json) ?? throw new JsonException())
                    Add(path, project);
            }
            catch (JsonException)
            {
                throw new WorkbenchError("附件引用无法读取，缓存已保留", WorkbenchFailure.Conflict);
            }
        }
        return references;

        void Add(string path, string? project)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (Path.IsPathFullyQualified(path)) references.Add(Path.GetFullPath(path));
            else
            {
                references.Add(Path.GetFullPath(path, root));
                if (project != null && Path.IsPathFullyQualified(project))
                    references.Add(Path.GetFullPath(path, project));
            }
        }
    }

    // 只释放当前托管目录的 GUID.md。话题归档中的同名原件不参与扫描。
    private static bool IsManagedLogFile(string path, string directory) =>
        Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _) &&
        Path.GetExtension(path).Equals(".md", StringComparison.OrdinalIgnoreCase) &&
        ProjectFolders.Same(Path.GetDirectoryName(path), directory);

    private sealed class CacheSweep(HashSet<string> references, string[] protectedPaths, bool remove)
    {
        private static readonly HashSet<string> ProtectedSegments = new(StringComparer.OrdinalIgnoreCase)
        {
            KnowledgeFiles.Folder, ".attachments", "engine-profiles", ".codex", ".claude", ".copilot", ".cursor",
            ".qwen", ".gemini", ".deepseek", ".codebuddy", ".trae", ".qoder", ".zcode", "opencode"
        };

        private readonly HashSet<string> files = new(ProjectFolders.Comparer);
        private int directories, skipped;
        private long bytes;
        internal WorkbenchCacheTotals Totals => new(files.Count, directories, bytes, skipped);

        internal void Scan(string directory, bool uploads)
        {
            if (StagedChatUploads.Contains(directory) || !Directory.Exists(directory) || IsProtected(directory)) return;
            Try(() =>
            {
                using var guard = WorkspaceDirectoryGuard.Open(directory);
                foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                {
                    if (entry is FileInfo file && (uploads || IsManagedLogFile(file.FullName, directory)))
                        Try(() => RemoveFile(guard, file));
                    else if (uploads && entry is DirectoryInfo batch && Guid.TryParseExact(batch.Name, "N", out _))
                        Try(() => RemoveBatch(guard, batch));
                }
            });
        }

        private void RemoveBatch(WorkspaceDirectoryGuard parent, DirectoryInfo batch)
        {
            if (StagedChatUploads.Contains(batch.FullName) || Keep(batch) || IsProtected(batch.FullName)) return;
            bool empty = true;
            using (var guard = WorkspaceDirectoryGuard.Open(batch.FullName))
            {
                // 群聊上传只创建一层批次目录。保留子目录和链接，逐文件核对引用。
                foreach (var entry in batch.EnumerateFileSystemInfos())
                    empty &= entry is FileInfo file && Try(() => RemoveFile(guard, file));
            }
            if (!empty) return;
            if (remove) parent.DeleteEmptyDirectory(batch.FullName);
            directories++;
        }

        private bool RemoveFile(WorkspaceDirectoryGuard guard, FileInfo file)
        {
            if (Keep(file)) return false;
            if (files.Contains(file.FullName)) return true;
            long size = file.Length;
            if (remove) guard.Delete(file.FullName);
            files.Add(file.FullName);
            bytes += size;
            return true;
        }

        private bool Keep(FileSystemInfo entry) =>
            (entry.Attributes & FileAttributes.ReparsePoint) != 0 || references.Contains(entry.FullName);

        private bool IsProtected(string directory) =>
            directory.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(ProtectedSegments.Contains) ||
            protectedPaths.Any(protectedPath => IsInside(protectedPath, directory));

        private static bool IsInside(string root, string path)
        {
            string relative = Path.GetRelativePath(root, path);
            return !Path.IsPathRooted(relative) && relative != ".." &&
                !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }

        private void Try(Action action) => Try(() => { action(); return true; });

        private bool Try(Func<bool> action)
        {
            try { return action(); }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or WorkbenchError)
            {
                skipped++;
                return false;
            }
        }
    }
}
