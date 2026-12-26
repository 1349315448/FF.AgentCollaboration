using System.Runtime.InteropServices;
using FF.AgentCollaboration.Domain;
using Microsoft.Win32.SafeHandles;

namespace FF.AgentCollaboration.Infrastructure.Files;

// 只操作平台创建的平铺文件。目录句柄逐层拒绝链接；不枚举 output，也不删除目录。
internal static class TopicCacheFile
{
    internal static string Folder(WorkbenchTopic topic) =>
        Path.Combine(ProjectFolders.Resolve(topic.Project),"output",".ff-cache",WorkbenchInput.Id(topic.Id));

    internal static string Name(string id) => WorkbenchInput.Id(id)+".tmp";

    internal static (string Path,string Identity) Create(WorkbenchTopic topic,string id)
    {
        var folder=Folder(topic);
        var project=ProjectFolders.Resolve(topic.Project);
        foreach (var part in new[]{"output",".ff-cache",WorkbenchInput.Id(topic.Id)})
        {
            using var parent=WorkspaceDirectoryGuard.Open(project);
            project=Path.Combine(project,part);
            parent.EnsureChild(project);
        }
        using var directory=WorkspaceDirectoryGuard.Open(folder);
        var path=Path.Combine(folder,Name(id));
        using var stream=directory.Create(path);
        return (path,Identity(stream.SafeFileHandle).Id);
    }

    // 清理时重取同一对象的变更戳，Windows 直接对已核验的独占句柄做删除标记。
    internal static CacheStamp Inspect(string folder,string id,string? deleteIfSealed=null) =>
        InspectOutput(folder,Name(id),deleteIfSealed);

    internal static CacheStamp InspectOutput(string folder,string name,string? deleteIfSealed=null)
    {
        if (name is "" or "." or ".." || name != Path.GetFileName(name))
            throw new IOException("无效文件名");
        using var directory=WorkspaceDirectoryGuard.Open(folder);
        string path=Path.Combine(folder,name);
        using var stream=OperatingSystem.IsWindows() ? null : directory.Read(path);
        using var windows=OperatingSystem.IsWindows() ? CreateFileW(path,
            deleteIfSealed==null ? 0x80000000u : 0x80010000u,0,0,3,0x00200000,0) : null;
        var handle=windows ?? stream!.SafeFileHandle;
        if (handle.IsInvalid) throw new IOException("缓存缺失或被占用");
        WorkspaceDirectoryGuard.VerifyFile(handle,path);
        if (stream!=null && flock(handle,6)!=0) throw new IOException("缓存被占用");
        var stamp=Stamp(handle);
        if (deleteIfSealed==null) return stamp;
        if (stamp.Seal!=deleteIfSealed) throw new IOException("缓存已变化");
        if (windows!=null)
        {
            int disposition=1;
            if (!SetFileInformationByHandle(handle,4,ref disposition,4)) throw new IOException("无法移除缓存");
        }
        else
        {
            using var current=directory.Read(path);
            if (Stamp(current.SafeFileHandle)!=stamp) throw new IOException("缓存已替换");
            directory.Delete(path);
        }
        return stamp;
    }

    private static CacheStamp Stamp(SafeFileHandle handle)
    {
        var (id,change)=Identity(handle);
        return new(id,RandomAccess.GetLength(handle),File.GetLastWriteTimeUtc(handle),change);
    }

    // 除 mtime 外校验系统 change time，防止等长改写后恢复 mtime 或同名替换。
    private static (string Id,long Change) Identity(SafeFileHandle handle)
    {
        if (OperatingSystem.IsWindows() && GetFileInformationByHandle(handle,out var info) &&
            info.Links==1 && (info.Attributes & (FileAttributes.ReparsePoint|FileAttributes.Directory))==0 &&
            GetFileInformationByHandleEx(handle,0,out var times,40))
            return ($"{info.Volume:X}:{info.High:X}:{info.Low:X}:{times.Created:X}",times.Change);
        if (OperatingSystem.IsLinux() && statx(handle,"",0x1000,0x7ff,out var stat)==0 &&
            (stat.Mask & 0x146)==0x146 && stat.Links==1 && (stat.Mode & 0xf000)==0x8000)
            return ($"{stat.Major:X}:{stat.Minor:X}:{stat.Inode:X}",checked(stat.Change*1000000000+stat.Ns));
        throw new IOException("无法验证单链接普通文件身份");
    }

    [StructLayout(LayoutKind.Explicit,Size=52)]
    private struct FileInfo
    {
        [FieldOffset(0)] public FileAttributes Attributes;
        [FieldOffset(28)] public uint Volume;
        [FieldOffset(40)] public uint Links;
        [FieldOffset(44)] public uint High;
        [FieldOffset(48)] public uint Low;
    }

    [StructLayout(LayoutKind.Explicit,Size=40)]
    private struct BasicInfo
    {
        [FieldOffset(0)] public long Created;
        [FieldOffset(24)] public long Change;
    }

    [StructLayout(LayoutKind.Explicit,Size=256)]
    private struct Stat
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(96)] public long Change;
        [FieldOffset(104)] public uint Ns;
        [FieldOffset(136)] public uint Major;
        [FieldOffset(140)] public uint Minor;
    }

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern SafeFileHandle CreateFileW(string path,uint access,uint share,nint attrs,uint disposition,uint flags,nint template);
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file,out FileInfo info);
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file,int type,out BasicInfo info,uint size);
    [DllImport("kernel32.dll")]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file,int type,ref int info,uint size);
    [DllImport("libc")]
    private static extern int statx(SafeFileHandle file,string path,int flags,uint mask,out Stat stat);
    [DllImport("libc")]
    private static extern int flock(SafeFileHandle file,int operation);
}
