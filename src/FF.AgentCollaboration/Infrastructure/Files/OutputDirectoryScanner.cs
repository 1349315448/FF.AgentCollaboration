using System.Text.RegularExpressions;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Files;

// Safely scans and selectively removes project output/ artifacts.
// Never crosses symlinks/reparse points, never touches fixed release bundles or referenced entries.
internal static class OutputDirectoryScanner
{
    private const int MaxVisitedFiles = 60_000;
    private const int MaxListedItems = 500;

    private static readonly HashSet<string> FixedReleaseDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "win-x64", "linux-x64", "linux-arm64", ".release-work"
    };

    private static readonly HashSet<string> FixedReleaseFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "FF.AgentCollaboration-win-x64.zip",
        "FF.AgentCollaboration-linux-x64.tar.gz",
        "FF.AgentCollaboration-linux-arm64.tar.gz",
        "ff-acp-update.json"
    };

    private static readonly Regex CleanDirPattern = new(
        @"^(?:build\d*|tmp(?:[-_.].*)?|temp(?:[-_.].*)?|replay[-_.].*|previous[-_.].*|obj|bin|\.dotnet|candidate)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex PackageExtPattern = new(
        @"\.(?:zip|tar\.gz|tgz|nupkg|msi|exe|dmg)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex DynamicVersionPattern = new(
        @"(?:^|[-_.])(?:v?\d+\.\d+(?:\.\d+)?|\d{4}-\d{2}-\d{2}|build\d*|tmp|temp|test|debug|backup|old|beta|alpha|rc\d*)(?:$|[-_.])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex TaskDirPattern = new(
        @"^\d{4}-\d{2}-\d{2}[-_]",
        RegexOptions.CultureInvariant);

    internal static string OutputFolder(string project) =>
        Path.Combine(ProjectFolders.Resolve(project), "output");

    internal static (OutputCleanupEntry[] Items, bool Truncated) Scan(
        string project,
        int days,
        IReadOnlySet<string> referencedPaths,
        IReadOnlySet<string> referencedScratchIds,
        IReadOnlyDictionary<string, TopicCacheEntry> scratchById)
    {
        string outputRoot = OutputFolder(project);
        if (!Directory.Exists(outputRoot)) return ([], false);

        using var guard = WorkspaceDirectoryGuard.Open(outputRoot);
        var cutoff = days > 0 ? DateTime.UtcNow.AddDays(-days) : DateTime.MaxValue;
        var results = new List<OutputCleanupEntry>();
        int visited = 0;
        bool truncated = false;

        IEnumerable<FileSystemInfo> topEntries;
        try
        {
            topEntries = new DirectoryInfo(outputRoot).EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new WorkbenchError("无法读取项目 output 目录，请检查访问权限", WorkbenchFailure.Forbidden);
        }

        foreach (var info in topEntries)
        {
            if (results.Count >= MaxListedItems || visited >= MaxVisitedFiles)
            {
                truncated = true;
                break;
            }
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                results.Add(new(info.Name, info.Name, info is DirectoryInfo, 0, 0,
                    info.LastWriteTimeUtc, "keep", "符号链接或重解析点（已跳过保护）", false));
                continue;
            }

            string name = info.Name;
            if (info is DirectoryInfo dir && name.Equals(".ff-cache", StringComparison.OrdinalIgnoreCase))
            {
                ScanFfCache(dir, referencedScratchIds, scratchById, cutoff, days, results, ref visited, ref truncated);
                continue;
            }

            bool isRef = IsReferenced(name, referencedPaths);
            if (info is FileInfo file)
            {
                var (cat, reason, defSel) = ClassifyTopFile(name, isRef);
                if (cat != "keep" && days > 0 && file.LastWriteTimeUtc >= cutoff) continue;
                results.Add(new(name, name, false, SafeLength(file), 1, file.LastWriteTimeUtc, cat, reason, defSel));
                visited++;
                continue;
            }

            if (info is DirectoryInfo subDir)
            {
                if (FixedReleaseDirs.Contains(name))
                {
                    var stats = Measure(subDir, ref visited, ref truncated);
                    string reason = name.Equals(".release-work", StringComparison.OrdinalIgnoreCase)
                        ? "隔离发布工作区（固定保留）"
                        : "固定命名发布目录（保留）";
                    results.Add(new(name, name, true, stats.Bytes, stats.Files, stats.ModifiedUtc, "keep", reason, false));
                    continue;
                }
                if (isRef)
                {
                    var stats = Measure(subDir, ref visited, ref truncated);
                    results.Add(new(name, name, true, stats.Bytes, stats.Files, stats.ModifiedUtc, "keep", "当前群聊或任务仍在引用", false));
                    continue;
                }
                if (CleanDirPattern.IsMatch(name))
                {
                    var stats = Measure(subDir, ref visited, ref truncated);
                    if (days > 0 && stats.ModifiedUtc >= cutoff) continue;
                    results.Add(new(name, name, true, stats.Bytes, stats.Files, stats.ModifiedUtc,
                        "clean", "构建或临时目录", true));
                    continue;
                }

                // Task or custom directory: separate cleanable build subdirs so users can clear temp files without losing docs/reports.
                ScanMixedDirectory(subDir, days, cutoff, referencedPaths, results, ref visited, ref truncated);
            }
        }

        var ordered = results
            .OrderByDescending(x => x.Bytes)
            .ThenBy(x => x.Category == "clean" ? 0 : x.Category == "confirm" ? 1 : 2)
            .ThenBy(x => x.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return (ordered, truncated);
    }

    private static (string Category, string Reason, bool DefaultSelected) ClassifyTopFile(string name, bool isRef)
    {
        if (isRef) return ("keep", "当前群聊或任务仍在引用", false);
        if (FixedReleaseFiles.Contains(name)) return ("keep", "固定命名发布包（保留）", false);
        if (PackageExtPattern.IsMatch(name) && DynamicVersionPattern.IsMatch(name))
            return ("clean", "动态版本包 / 历史构建包", true);
        if (PackageExtPattern.IsMatch(name))
            return ("confirm", "压缩包或安装包（未匹配固定保留名）", false);
        if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
            return ("clean", "临时文件或日志", true);
        return ("confirm", "未分类文件，请核对后再删", false);
    }

    private static void ScanFfCache(
        DirectoryInfo cacheRoot,
        IReadOnlySet<string> referencedScratchIds,
        IReadOnlyDictionary<string, TopicCacheEntry> scratchById,
        DateTime cutoff,
        int days,
        List<OutputCleanupEntry> results,
        ref int visited,
        ref bool truncated)
    {
        IEnumerable<DirectoryInfo> topicDirs;
        try { topicDirs = cacheRoot.EnumerateDirectories("*", SearchOption.TopDirectoryOnly); }
        catch { return; }

        foreach (var topicDir in topicDirs)
        {
            if (results.Count >= MaxListedItems || visited >= MaxVisitedFiles) { truncated = true; return; }
            if ((topicDir.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            IEnumerable<FileInfo> files;
            try { files = topicDir.EnumerateFiles("*.tmp", SearchOption.TopDirectoryOnly); }
            catch { continue; }
            foreach (var file in files)
            {
                if (results.Count >= MaxListedItems || visited >= MaxVisitedFiles) { truncated = true; return; }
                visited++;
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                string rel = $".ff-cache/{topicDir.Name}/{file.Name}";
                string id = Path.GetFileNameWithoutExtension(file.Name);
                bool known = scratchById.TryGetValue(id, out var entry);
                bool released = known && entry!.Seal != null;
                bool referenced = referencedScratchIds.Contains(id);
                string cat, reason;
                bool defSel = false;
                if (referenced)
                {
                    cat = "keep"; reason = "仍有消息、任务或附件引用";
                }
                else if (known && !released)
                {
                    cat = "keep"; reason = "Agent 登记缓存（尚未释放）";
                }
                else if (released)
                {
                    if (days > 0 && file.LastWriteTimeUtc >= cutoff) continue;
                    cat = "clean"; reason = "已释放的平台临时缓存"; defSel = true;
                }
                else
                {
                    if (days > 0 && file.LastWriteTimeUtc >= cutoff) continue;
                    cat = "confirm"; reason = "未登记的 .ff-cache 临时文件";
                }
                results.Add(new(rel, file.Name, false, SafeLength(file), 1, file.LastWriteTimeUtc, cat, reason, defSel));
            }
        }
    }

    private static void ScanMixedDirectory(
        DirectoryInfo dir,
        int days,
        DateTime cutoff,
        IReadOnlySet<string> referencedPaths,
        List<OutputCleanupEntry> results,
        ref int visited,
        ref bool truncated)
    {
        IEnumerable<FileSystemInfo> children;
        try { children = dir.EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly); }
        catch
        {
            results.Add(new(dir.Name, dir.Name, true, 0, 0, dir.LastWriteTimeUtc, "keep", "无法读取目录", false));
            return;
        }

        long cleanChildBytes = 0;
        long remainBytes = 0;
        int remainFiles = 0;
        DateTime remainLatest = dir.LastWriteTimeUtc;
        bool hasCleanChildren = false;

        foreach (var child in children)
        {
            if (results.Count >= MaxListedItems || visited >= MaxVisitedFiles) { truncated = true; break; }
            string rel = $"{dir.Name}/{child.Name}";
            bool isReparse = (child.Attributes & FileAttributes.ReparsePoint) != 0;
            if (isReparse)
            {
                results.Add(new(rel, rel, child is DirectoryInfo, 0, 0, child.LastWriteTimeUtc, "keep", "符号链接或重解析点（已跳过保护）", false));
                continue;
            }
            if (child is DirectoryInfo sub && CleanDirPattern.IsMatch(child.Name) && !IsReferenced(rel, referencedPaths))
            {
                var stats = Measure(sub, ref visited, ref truncated);
                cleanChildBytes += stats.Bytes;
                hasCleanChildren = true;
                if (days == 0 || stats.ModifiedUtc < cutoff)
                {
                    results.Add(new(rel, rel, true, stats.Bytes, stats.Files, stats.ModifiedUtc,
                        "clean", "任务临时构建子项（不影响验收文档）", true));
                }
            }
            else if (child is FileInfo f)
            {
                visited++;
                if (PackageExtPattern.IsMatch(f.Name) && DynamicVersionPattern.IsMatch(f.Name) && !IsReferenced(rel, referencedPaths))
                {
                    cleanChildBytes += SafeLength(f);
                    hasCleanChildren = true;
                    if (days == 0 || f.LastWriteTimeUtc < cutoff)
                    {
                        results.Add(new(rel, rel, false, SafeLength(f), 1, f.LastWriteTimeUtc,
                            "clean", "任务目录内的动态版本包", true));
                    }
                }
                else
                {
                    remainBytes += SafeLength(f);
                    remainFiles++;
                    if (f.LastWriteTimeUtc > remainLatest) remainLatest = f.LastWriteTimeUtc;
                }
            }
            else if (child is DirectoryInfo otherDir)
            {
                var stats = Measure(otherDir, ref visited, ref truncated);
                remainBytes += stats.Bytes;
                remainFiles += stats.Files;
                if (stats.ModifiedUtc > remainLatest) remainLatest = stats.ModifiedUtc;
            }
        }

        if (remainFiles > 0 || !hasCleanChildren)
        {
            bool remainReferenced = IsReferenced(dir.Name, referencedPaths);
            if (remainReferenced || days == 0 || remainLatest < cutoff)
            {
                string cat = remainReferenced ? "keep" : "confirm";
                string reason = remainReferenced
                    ? "目录内有内容被当前群聊或任务引用"
                    : hasCleanChildren
                        ? "任务目录其余内容（含文档/截图/补丁，确认后整目录移除）"
                        : TaskDirPattern.IsMatch(dir.Name)
                            ? "任务目录（可能含验收记录/截图/补丁，默认不勾选）"
                            : "未分类目录，请核对后再删";
                results.Add(new(dir.Name, dir.Name, true, remainBytes, remainFiles, remainLatest, cat, reason, false));
            }
        }
        _ = cleanChildBytes;
    }

    internal static (long Bytes, int Files, DateTime ModifiedUtc) Measure(DirectoryInfo root, ref int visited, ref bool truncated)
    {
        long bytes = 0;
        int files = 0;
        DateTime latest = root.LastWriteTimeUtc;
        var stack = new Stack<DirectoryInfo>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            if (visited >= MaxVisitedFiles) { truncated = true; break; }
            var current = stack.Pop();
            IEnumerable<FileSystemInfo> items;
            try { items = current.EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly); }
            catch { continue; }
            foreach (var item in items)
            {
                if (visited >= MaxVisitedFiles) { truncated = true; break; }
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (item.LastWriteTimeUtc > latest) latest = item.LastWriteTimeUtc;
                if (item is FileInfo f)
                {
                    visited++;
                    files++;
                    bytes += SafeLength(f);
                }
                else if (item is DirectoryInfo d)
                {
                    stack.Push(d);
                }
            }
        }
        return (bytes, files, latest);
    }

    internal static bool IsSafeRelativePath(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Length > 320 || relative.Contains('\\') ||
            relative.StartsWith('/') || relative.Contains(':'))
            return false;
        var parts = relative.Split('/');
        if (parts.Any(p => p.Length == 0 || p is "." or "..")) return false;
        if (parts.Length == 1 && (FixedReleaseDirs.Contains(parts[0]) || FixedReleaseFiles.Contains(parts[0]) ||
            parts[0].Equals(".ff-cache", StringComparison.OrdinalIgnoreCase)))
            return false;
        return true;
    }

    internal static void DeleteEntry(string project, string relative)
    {
        if (!IsSafeRelativePath(relative))
            throw new WorkbenchError("不允许删除受保护或无效路径", WorkbenchFailure.Forbidden);
        string outputRoot = OutputFolder(project);
        using var guard = WorkspaceDirectoryGuard.Open(outputRoot);
        string full = Path.GetFullPath(Path.Combine(outputRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
        string prefix = outputRoot.EndsWith(Path.DirectorySeparatorChar) ? outputRoot : outputRoot + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new WorkbenchError("路径超出项目 output 目录", WorkbenchFailure.Forbidden);
        if (!File.Exists(full) && !Directory.Exists(full)) return;
        var attrs = File.GetAttributes(full);
        if ((attrs & FileAttributes.ReparsePoint) != 0)
            throw new WorkbenchError("拒绝删除符号链接或重解析点", WorkbenchFailure.Forbidden);

        if ((attrs & FileAttributes.Directory) == 0)
        {
            ClearReadOnly(full);
            File.Delete(full);
            return;
        }
        DeleteDirectorySafely(new DirectoryInfo(full));
    }

    private static void DeleteDirectorySafely(DirectoryInfo root)
    {
        foreach (var child in root.EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly))
        {
            if ((child.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new WorkbenchError("目录内含链接或重解析点，已跳过删除", WorkbenchFailure.Forbidden);
            if (child is DirectoryInfo sub)
            {
                DeleteDirectorySafely(sub);
            }
            else if (child is FileInfo f)
            {
                ClearReadOnly(f.FullName);
                f.Delete();
            }
        }
        if ((root.Attributes & FileAttributes.ReadOnly) != 0)
            root.Attributes &= ~FileAttributes.ReadOnly;
        root.Delete(recursive: false);
    }

    private static void ClearReadOnly(string path)
    {
        var attrs = File.GetAttributes(path);
        if ((attrs & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
    }

    private static long SafeLength(FileInfo file)
    {
        try { return file.Length; }
        catch { return 0; }
    }

    private static bool IsReferenced(string relative, IReadOnlySet<string> referencedPaths)
    {
        string lower = relative.Replace('\\', '/').ToLowerInvariant();
        foreach (var r in referencedPaths)
        {
            if (r == lower || r.StartsWith(lower + "/", StringComparison.Ordinal)) return true;
        }
        return false;
    }
}
