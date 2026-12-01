using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed record TaskWorkspace(string Id, string Name, string Topic, string Project, string Path, string Branch);

internal sealed partial class WorkbenchStore
{
    internal List<TaskWorkspace> TaskWorkspaces() => Read(
        "SELECT id,name,topic,project,path,branch FROM task_workspaces ORDER BY rowid",
        row => new TaskWorkspace(row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4), row.GetString(5)));

    internal string LogicalProject(string path) =>
        TaskWorkspaces().FirstOrDefault(item => ProjectFolders.Same(item.Path,path))?.Project ?? path;

    internal string WorkspacePath(string path)
    {
        var workspace = TaskWorkspaces().FirstOrDefault(item => ProjectFolders.Same(item.Path,path));
        if (workspace is null) return RegisteredProject(path);
        RegisteredProject(workspace.Project);
        var resolved = ProjectFolders.Resolve(workspace.Path);
        var metadata = Path.Combine(resolved,".git");
        if (!File.Exists(metadata) || !ProjectFolders.Same(KnowledgeGitRules.LinkedMetadata(metadata), CommonGitDirectory(workspace.Project)))
            throw new WorkbenchError("任务工作区与原仓库的 Git 绑定已失效",WorkbenchFailure.Conflict);
        return resolved;
    }

    private static string CommonGitDirectory(string project)
    {
        var metadata=Path.Combine(project,".git");
        return File.Exists(metadata) ? KnowledgeGitRules.LinkedMetadata(metadata) : metadata;
    }

    internal async Task<TaskWorkspace> CreateTaskWorkspace(string id, string? requestedName, CancellationToken ct)
    {
        var topic=Topic(WorkbenchInput.Id(id));
        if (topic.Status!="active") throw new WorkbenchError("请先重新打开这个小组",WorkbenchFailure.Conflict);
        string project=RegisteredProject(topic.Project);
        string name=WorkbenchInput.Text(requestedName,"工作区名称",70);
        var workspaceId=Guid.NewGuid().ToString("N");
        var parent=Directory.GetParent(project)?.FullName ?? throw new WorkbenchError("仓库根目录需要有上级文件夹");
        var workspaceRoot=Path.Combine(parent,".ff-worktrees");
        TopicArchive.CheckPath(workspaceRoot);
        Directory.CreateDirectory(workspaceRoot);
        using var directory=WorkspaceDirectoryGuard.Open(workspaceRoot);
        var workspace=new TaskWorkspace(workspaceId,name,topic.Id,project,Path.Combine(workspaceRoot,workspaceId),"ff/task-"+workspaceId);
        Exec("INSERT INTO task_workspaces VALUES($p0,$p1,$p2,$p3,$p4,$p5)",
            workspace.Id,workspace.Name,workspace.Topic,workspace.Project,workspace.Path,workspace.Branch);
        try { await new GitWorkspaceService(project).CreateWorktree(workspace.Path,workspace.Branch,ct); }
        catch
        {
            if (!File.Exists(Path.Combine(workspace.Path,".git"))) Exec("DELETE FROM task_workspaces WHERE id=$p0",workspace.Id);
            throw;
        }
        return workspace;
    }
}
