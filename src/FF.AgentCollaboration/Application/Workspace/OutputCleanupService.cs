using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Application;

internal sealed class OutputCleanupService
{
    private sealed record Plan(
        SecretPage Page,
        string Project,
        int Days,
        DateTime Expires,
        Dictionary<string, OutputCleanupEntry> ByPath);

    private readonly Dictionary<string, Plan> plans = new();

    internal OutputCleanupPreview Preview(WorkbenchStore db, SecretPage page, string project, int days)
    {
        if (days is not (0 or 7 or 15 or 30))
            throw new WorkbenchError("请选择全部时间或 7 / 15 / 30 天前");
        string resolved = db.RegisteredProject(project);
        string folder = OutputDirectoryScanner.OutputFolder(resolved);
        var (items, truncated) = Scan(db,resolved,days);
        string token = Guid.NewGuid().ToString("N");
        lock (plans)
        {
            foreach (var key in plans.Where(x => x.Value.Expires <= DateTime.UtcNow || x.Value.Page == page).Select(x => x.Key).ToArray())
                plans.Remove(key);
            if (plans.Count >= 32) plans.Remove(plans.MinBy(p => p.Value.Expires).Key);
            plans[token] = new(page, resolved, days, DateTime.UtcNow.AddMinutes(10),
                items.ToDictionary(x => x.Path, ProjectFolders.Comparer));
        }

        var clean = items.Where(x => x.Category == "clean").ToArray();
        var confirm = items.Where(x => x.Category == "confirm").ToArray();
        var keep = items.Where(x => x.Category == "keep").ToArray();
        return new(
            token, resolved, folder, days,
            items.Sum(x => x.Bytes),
            clean.Length, clean.Sum(x => x.Bytes),
            confirm.Length, confirm.Sum(x => x.Bytes),
            keep.Length, keep.Sum(x => x.Bytes),
            items, truncated);
    }

    internal OutputCleanupResult Clean(
        WorkbenchStore db,
        SecretPage page,
        string project,
        int days,
        string token,
        string[] paths,
        bool confirmAttachments, Func<bool> active)
    {
        if (paths.Length == 0 || paths.Length > 500)
            throw new WorkbenchError("请选择要清理的项目");
        string resolved = db.RegisteredProject(project);
        Plan plan;
        lock (plans)
        {
            if (!plans.TryGetValue(token, out var pending) || pending.Page != page ||
                !ProjectFolders.Same(pending.Project, resolved) || pending.Days != days ||
                pending.Expires <= DateTime.UtcNow)
                throw new WorkbenchError("预览已失效，请重新扫描", WorkbenchFailure.Conflict);
            plan = pending;
            plans.Remove(token);
        }

        var requested = paths.Distinct(ProjectFolders.Comparer).ToArray();
        foreach (var path in requested)
        {
            if (string.IsNullOrEmpty(path) || !plan.ByPath.TryGetValue(path, out var entry) || entry.Category == "keep" ||
                entry.Category=="confirm" && !confirmAttachments)
                throw new WorkbenchError("包含受保护或不在本次预览中的路径", WorkbenchFailure.Forbidden);
        }

        int deleted = 0, failed = 0;
        long freed = 0;
        var errors = new List<string>();
        var (latest,_) = Scan(db,resolved,days);
        var current=latest.ToDictionary(x=>x.Path,ProjectFolders.Comparer);
        string folder=OutputDirectoryScanner.OutputFolder(resolved);
        db.WithScratchLock(() =>
        {
            var usage=db.OutputReferences(resolved);
            var scratch=db.ProjectScratchEntries(resolved).ToDictionary(e=>e.Id);
            foreach (var rel in requested)
            {
                if (!active()) throw new WorkbenchError("页面已离线，已停止后续清理", WorkbenchFailure.Forbidden);
                var entry=plan.ByPath[rel];
                try
                {
                    if (entry.Seal==null || !current.TryGetValue(rel,out var now) || now!=entry ||
                        OutputDirectoryScanner.Changed(usage,entry))
                        throw new IOException("文件或引用已变化，请重新扫描");
                    var path=Path.Combine(folder,entry.Path.Replace('/',Path.DirectorySeparatorChar));
                    TopicCacheFile.InspectOutput(Path.GetDirectoryName(path)!,entry.Name,entry.Seal);
                    if(entry.Path.StartsWith(".ff-cache/") && scratch.TryGetValue(Path.GetFileNameWithoutExtension(path),out var cache))
                        db.ForgetProjectScratch(resolved,cache);
                    deleted++;
                    freed+=entry.Bytes;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or WorkbenchError)
                {
                    failed++;
                    if (errors.Count<8) errors.Add($"{rel}：{e.Message}");
                }
            }
        });
        return new(deleted, freed, failed, errors.ToArray());
    }

    private static (OutputCleanupEntry[],bool) Scan(WorkbenchStore db,string project,int days)
    {
        HashSet<string>? git;
        try { git=new GitWorkspaceService(project).OutputProtection().GetAwaiter().GetResult(); }
        catch (Exception e) when(e is WorkbenchError or IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            git=null; // 状态不可核实时整批保护
        }
        return OutputDirectoryScanner.Scan(project,days,db.OutputReferences(project),git,
            db.ProjectScratchEntries(project).ToDictionary(e=>e.Id));
    }
}
