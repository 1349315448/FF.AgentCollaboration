using System.Globalization;
using System.Text.RegularExpressions;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Files;

internal static class OutputDirectoryScanner
{
    private static readonly Regex Temporary = new(
        @"^(?:build\d*|tmp(?:[-_.].*)?|temp(?:[-_.].*)?|replay[-_.].*|obj|bin|candidate)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Protected = new(
        @"^(?:\.release-work.*|\.git|\.ff-updates|node_modules|rollback.*|previous.*|backup.*|回滚.*|备份.*|win-x64|linux-x64|linux-arm64|ff-acp-update\.json|FF\.AgentCollaboration(?:\.Signaling)?-(?:win-x64|linux-x64|linux-arm64)\.(?:zip|tar\.gz))$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Archive = new(@"\.(?:zip|tar|gz|tgz|7z|rar|msi|nupkg|dmg)$",RegexOptions.IgnoreCase);
    internal static string OutputFolder(string project) => Path.Combine(ProjectFolders.Resolve(project),"output");

    internal static (OutputCleanupEntry[] Items,bool Truncated) Scan(
        string project,int days,OutputUsage usage,HashSet<string>? git,
        Dictionary<string,TopicCacheEntry> scratch)
    {
        var folder=OutputFolder(project);
        if (!Directory.Exists(folder)) return ([],false);
        var active=usage.Active.Select(s=>s.Replace('\\','/')).Where(s=>s.Contains("output/",StringComparison.OrdinalIgnoreCase)).ToArray();
        var visited=new List<(FileSystemInfo File,string Path,string? Lock)>();
        bool truncated=false;
        var incomplete=new HashSet<string>();
        int remaining=0;
        void Walk(DirectoryInfo parent,int depth,string branch)
        {
            using var guard=WorkspaceDirectoryGuard.Open(parent.FullName);
            // 发布根各有独立额度，先枚举版本；单个杂目录超限不能影响相邻版本的保留判断。
            var entries=parent.EnumerateFileSystemInfos();
            if(depth==0) entries=entries.OrderByDescending(x=>x.Name is "workbench-release" or "signal-release");
            foreach(var file in entries)
            {
                if (depth==0)
                {
                    branch=file.Name;
                    remaining=branch is "workbench-release" or "signal-release"?10000:500;
                }
                if(--remaining<0 || depth>24 || visited.Count>=30000 && branch is not ("workbench-release" or "signal-release"))
                {
                    truncated=true;
                    incomplete.Add(branch);
                    if (depth==0) continue;
                    visited.Add((parent,Path.GetRelativePath(folder,parent.FullName).Replace(Path.DirectorySeparatorChar,'/'),"超过本目录扫描上限，未列出部分保留"));
                    return;
                }
                var path=Path.GetRelativePath(folder,file.FullName).Replace(Path.DirectorySeparatorChar,'/');
                string? reason = (file.Attributes & FileAttributes.ReparsePoint)!=0 || file.Name.Contains('\\') ? "链接或路径不明确"
                    : file is DirectoryInfo && (Protected.IsMatch(file.Name) || Path.Exists(Path.Combine(file.FullName,".git"))) ? "固定发布、回滚、仓库或依赖目录"
                    : null;
                if (file is DirectoryInfo dir && reason==null)
                {
                    try { Walk(dir,depth+1,branch); }
                    catch(Exception e) when (Unavailable(e)) { incomplete.Add(branch); visited.Add((file,path,"目录无法安全读取")); }
                    if(depth>0 && remaining<0) return;
                }
                else
                {
                    if (reason!=null && (file is DirectoryInfo || file.Attributes.HasFlag(FileAttributes.ReparsePoint))) incomplete.Add(branch);
                    visited.Add((file,path,reason));
                }
            }
        }
        Walk(new DirectoryInfo(folder),0,"");
        var releases=new OutputReleases(usage.Releases,visited.Select(x=>OutputReleases.Parse(x.Path)).OfType<OutputReleases.Package>());
        var cutoff=days==0?DateTime.MaxValue:DateTime.UtcNow.AddDays(-days);
        var results=new List<OutputCleanupEntry>();
        foreach(var (file,path,locked) in visited)
        {
            var info=file as FileInfo;
            if (file.LastWriteTimeUtc>cutoff) continue;
            var package=OutputReleases.Parse(path);
            var parts=path.Split('/');
            var group=package?.Group ?? (parts.Length==1?"output":path[..path.LastIndexOf('/')]);
            string category="keep",reason=locked??"无法确认用途";
            long bytes=0;
            CacheStamp? stamp=null;
            usage.Attachments.TryGetValue(path,out var ids);
            try
            {
                if (info!=null && locked==null)
                {
                    bytes=info.Length;
                    if (git==null || git.Contains(path)) reason="版本控制文件、未提交或 Git 状态未知";
                    else if (active.Any(s=>References(s,path))) reason="未投递或在用引用";
                    else if (AppContext.BaseDirectory.StartsWith(folder+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)
                        && file.FullName.StartsWith(AppContext.BaseDirectory,StringComparison.OrdinalIgnoreCase)) reason="正在使用的工作台";
                    else if (package==null && (Protected.IsMatch(file.Name) || parts[0] is "signal-release" or "workbench-release"))
                        reason="固定发布或未核实的版本资料";
                    else
                    {
                        if (package!=null)
                            (category,reason)=incomplete.Contains(parts[0])?("keep","版本扫描不完整"):releases.Check(package,file.FullName);
                        else if (parts[0]==".ff-cache")
                        {
                            stamp=TopicCacheFile.InspectOutput(info.DirectoryName!,file.Name);
                            if (parts.Length==3 && file.Extension==".tmp" && scratch.TryGetValue(Path.GetFileNameWithoutExtension(path),out var entry)
                                && entry.Seal==stamp.Seal && ids==null) (category,reason)=("clean","已释放的平台缓存");
                            else reason="未释放、变更或仍被引用的缓存";
                        }
                        else if (ids!=null) category="confirm";
                        else if (Archive.IsMatch(file.Name)) reason="未核实发布副本或用途的归档";
                        else if (IsTemporary(parts,file.Extension))
                            (category,reason)=("clean","临时构建或日志");
                        if (category!="keep")
                            stamp ??= TopicCacheFile.InspectOutput(info.DirectoryName!,file.Name);
                        if (category!="keep" && ids!=null)
                            (category,reason)=("confirm",$"影响 {ids.Count} 条历史附件，删除后消息保留、附件不可用");
                    }
                }
            }
            catch(Exception e) when (Unavailable(e)) { (category,reason)=("keep","文件占用、链接或校验失败"); }
            results.Add(new(path,file.Name,info==null,bytes,info==null?0:1,file.LastWriteTimeUtc,category,reason,
                Group:group,AttachmentCount:ids?.Count??0)
                {HistoricalPackage=package!=null, Seal=stamp?.Seal, References=ids==null?null:string.Join(",",ids.Order())});
        }
        return (results.OrderByDescending(x=>OutputReleases.Parse(x.Path)!=null).ThenBy(x=>x.Group).ThenBy(x=>x.Path).ToArray(),truncated);
    }

    private static bool IsTemporary(string[] parts,string extension)
    {
        if(parts.Length==1) return extension.ToLowerInvariant() is ".tmp" or ".log";
        if(Temporary.IsMatch(parts[0])) return true;
        return parts.Length>2 && parts[0].Length>10 && parts[0][10] is '-' or '_' &&
            DateOnly.TryParseExact(parts[0][..10],"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out _) &&
            Temporary.IsMatch(parts[1]);
    }

    private static bool Unavailable(Exception e) => e is IOException or UnauthorizedAccessException or WorkbenchError;

    internal static bool Changed(OutputUsage usage,OutputCleanupEntry entry)
    {
        usage.Attachments.TryGetValue(entry.Path,out var ids);
        return entry.References!=(ids==null?null:string.Join(",",ids.Order())) ||
            usage.Active.Any(s=>References(s.Replace('\\','/'),entry.Path));
    }

    private static bool References(string text,string path)
    {
        for (var rel="output/"+path;rel.Length>6;rel=rel[..rel.LastIndexOf('/')])
        {
            var pos=text.IndexOf(rel,StringComparison.OrdinalIgnoreCase);
            if(pos<0) continue;
            var end=pos+rel.Length;
            if(end==text.Length || text[end]!='/' || rel.Length==path.Length+7) return true;
        }
        return false;
    }
}
