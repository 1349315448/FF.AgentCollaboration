using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace FF.AgentCollaboration.Infrastructure.Files;

internal sealed class SecretFileLease : IDisposable
{
    private const UnixFileMode DirectoryMode=UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFileMode=UnixFileMode.UserRead|UnixFileMode.UserWrite;
    internal string DirectoryPath { get; }

    internal SecretFileLease(string data)
    {
        string root=Root(data);
        PrivateDirectory(root);
        DirectoryPath=Path.Combine(root,Guid.NewGuid().ToString("N"));
        PrivateDirectory(DirectoryPath);
    }

    internal string Write(string name,ReadOnlySpan<byte> bytes)
    {
        string folder=Path.Combine(DirectoryPath,Guid.NewGuid().ToString("N"));
        PrivateDirectory(folder);
        string path=Path.Combine(folder,name);
        using var output=OperatingSystem.IsWindows() ? WindowsFile(path) : new FileStream(path,new FileStreamOptions
        {
            Mode=FileMode.CreateNew, Access=FileAccess.Write, Share=FileShare.None, UnixCreateMode=PrivateFileMode
        });
        output.Write(bytes);
        return path;
    }

    // The workbench owns the data directory lock before sweeping, so any owned lease here belongs to a previous run.
    internal static void Sweep(string data)
    {
        string root=Root(data);
        TopicArchive.CheckPath(root);
        if(!Directory.Exists(root)) return;
        PrivateDirectory(root);
        foreach(var folder in new DirectoryInfo(root).EnumerateDirectories())
            if(Guid.TryParseExact(folder.Name,"N",out _))
                Delete(folder);
    }

    public void Dispose()
    {
        var folder=new DirectoryInfo(DirectoryPath);
        if(folder.Exists) Delete(folder);
    }

    private static string Root(string data) => Path.Combine(Path.GetFullPath(data),"secret-file-leases");

    private static void PrivateDirectory(string path)
    {
        TopicArchive.CheckPath(path);
        if(OperatingSystem.IsWindows()) WindowsDirectory(path);
        else
        {
            Directory.CreateDirectory(path,DirectoryMode);
            File.SetUnixFileMode(path,DirectoryMode);
        }
    }

    private static void Delete(DirectoryInfo folder)
    {
        TopicArchive.CheckPath(folder.Parent!.FullName);
        // Delete links as entries. Directory.Delete also avoids descending into reparse points in the subtree.
        folder.Delete(recursive:(folder.Attributes & FileAttributes.ReparsePoint)==0);
    }

    [SupportedOSPlatform("windows")]
    private static void WindowsDirectory(string path)
    {
        var directory=new DirectoryInfo(path);
        var security=new DirectorySecurity();
        using var identity=WindowsIdentity.GetCurrent();
        var user=identity.User ?? throw new UnauthorizedAccessException("当前用户缺少 Windows SID");
        security.SetAccessRuleProtection(true,false);
        security.AddAccessRule(new(user,FileSystemRights.FullControl,InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,
            PropagationFlags.None,AccessControlType.Allow));
        if(directory.Exists) directory.SetAccessControl(security);
        else directory.Create(security);
    }

    [SupportedOSPlatform("windows")]
    private static FileStream WindowsFile(string path)
    {
        var security=new FileSecurity();
        using var identity=WindowsIdentity.GetCurrent();
        var user=identity.User ?? throw new UnauthorizedAccessException("当前用户缺少 Windows SID");
        security.SetAccessRuleProtection(true,false);
        security.AddAccessRule(new(user,FileSystemRights.FullControl,AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew,FileSystemRights.Write,FileShare.None,4096,FileOptions.None,security);
    }
}
