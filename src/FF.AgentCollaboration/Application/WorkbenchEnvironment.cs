using FF.AgentCollaboration.Infrastructure.Processes;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Engines;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Infrastructure.Terminal;

namespace FF.AgentCollaboration.Application;

internal sealed record RepairRequest(string Item);
internal sealed record HealthItem(string Id, string Name, bool Ready, string Description, string? Repair = null);
internal sealed record InstalledEngine(string Engine, bool Installed, string? Path, string? Version, string? Diagnostic);

internal static class WorkbenchEnvironment
{
    internal static string[] Engines => EngineNames.All;

    internal static async Task<InstalledEngine> EngineDetails(string engine, CancellationToken ct)
    {
        string? path = EngineExecutable.TryFindExecutable(engine);
        string? version = await EngineExecutable.InstalledVersion(engine, path, ct);
        return new(engine, path != null, path, version,
            path != null && string.IsNullOrWhiteSpace(version) ? "版本检测失败，请检查此 CLI 和运行依赖" : null);
    }

    internal static async Task<HealthItem[]> Inspect(WorkbenchStore store, string data, CancellationToken ct)
    {
        var (archive, handoffs) = store.Directories;
        var winget = EngineInstallation.Winget();
        var result = new List<HealthItem>();
        if (OperatingSystem.IsWindows())
        {
            string directory = WindowsTerminalProcess.ConsoleDirectory;
            bool ready = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763) && WindowsTerminalProcess.HasConsoleHost;
            result.Add(new("conpty", "Windows ConPTY", ready, ready ? directory :
                $"需要 Windows 10 1809 或更高版本，并在 {directory} 安装配套的 OpenConsole.exe 和 conpty.dll。"));
        }
        else
        {
            string helper = UnixTerminalProcess.Helper;
            bool ready = HostCommand.IsUnixExecutable(helper);
            result.Add(new("pty", "Unix PTY", ready, ready ? helper : "缺少可执行的 FF.AgentCollaboration.Pty，请使用对应平台的完整发布目录。"));
        }
        foreach (var (id, label, path) in new[] {
            ("winget", "WinGet", winget), ("node", "Node.js", HostCommand.Node),
            ("npm", "npm", HostCommand.Npm), ("git", "Git", HostCommand.Git) })
        {
            if (id == "winget" && !OperatingSystem.IsWindows()) continue;
            string? version = await HostCommand.Version(path, ct);
            bool ready = !string.IsNullOrWhiteSpace(version);
            result.Add(new(id, label, ready, ready ? version! : "未找到可运行的 " + label,
                ready ? null : id == "winget" ? "store" : winget == null ? null : "install"));
        }
        bool projectArchives = store.ProjectArchives;
        foreach (var (id, label, path) in new[] { ("data_dir", "缓存目录", data), ("archive_root", "话题归档", archive), ("handoffs", "长消息交接", handoffs) })
        {
            if (id == "archive_root" && projectArchives) continue;
            try { CheckStorage(id, path); result.Add(new(id, label, true, path)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or WorkbenchError)
            { result.Add(new(id, label, false, path + " · " + error.Message, "directory")); }
        }
        result.Add(CollaborationSkill.Inspect());
        return result.ToArray();
    }

    private static void CheckStorage(string item, string path)
    {
        StorageDirectories.CheckDirectory(path);
        if (item == "data_dir")
        {
            using var db = File.Open(Path.Combine(path, "workbench.sqlite"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        }
    }

    internal static async Task Repair(WorkbenchStore store, string data, string item)
    {
        var (archive, handoffs) = store.Directories;
        if (item == CollaborationSkill.Id)
        {
            var skill = CollaborationSkill.Inspect(retireLegacy: true);
            if (!skill.Ready) throw new WorkbenchError(skill.Description, WorkbenchFailure.Unavailable);
            return;
        }
        if (item is "data_dir" or "archive_root" or "handoffs")
        {
            if (item == "archive_root" && store.ProjectArchives) throw new WorkbenchError("话题归档由项目知识库自动管理");
            string path = item switch { "data_dir" => data, "archive_root" => archive, _ => handoffs };
            TopicArchive.CheckPath(path);
            Directory.CreateDirectory(path);
            CheckStorage(item, path);
            return;
        }
        if (!OperatingSystem.IsWindows()) throw new WorkbenchError("请通过本机的软件包管理器安装运行依赖", WorkbenchFailure.Unavailable);
        string package = item switch
        {
            "node" or "npm" => "OpenJS.NodeJS.LTS",
            "git" => "Git.Git",
            _ => throw new WorkbenchError("请选择可修复的环境项")
        };
        string manager = EngineInstallation.Winget() ?? throw new WorkbenchError("请先安装 Windows 应用安装程序", WorkbenchFailure.Unavailable);
        int code = await EngineInstallation.Run(manager, ["install", "--id", package, "--exact", "--source", "winget", "--silent",
            "--disable-interactivity", "--accept-package-agreements", "--accept-source-agreements"]);
        string? executable = item == "npm" ? HostCommand.Npm : item == "node" ? HostCommand.Node : HostCommand.Git;
        if (string.IsNullOrWhiteSpace(await HostCommand.Version(executable, CancellationToken.None)))
            throw new WorkbenchError($"WinGet 返回 {code}，尚未检测到可用的 {item}，请检查安装程序。", WorkbenchFailure.Unavailable);
    }
}
