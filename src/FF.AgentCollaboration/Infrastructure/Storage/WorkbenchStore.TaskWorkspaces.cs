using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed record TaskWorkspace(string Id, string Name, string Topic, string Project, string Path, string Branch);

internal sealed partial class WorkbenchStore
{
    internal List<TaskWorkspace> TaskWorkspaces() =>
        ReadSnapshot(() => new ProjectPreferenceRepository(Db).TaskWorkspaces());

    internal string LogicalProject(string path) =>
        ReadSnapshot(() => new ProjectPreferenceRepository(Db).LogicalProject(path));

    internal string WorkspacePath(string path) =>
        ReadSnapshot(() => new ProjectPreferenceRepository(Db).WorkspacePath(path));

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
        Atomic(() => new ProjectPreferenceRepository(Db).AddWorkspace(workspace));
        try { await new GitWorkspaceService(project).CreateWorktree(workspace.Path,workspace.Branch,ct); }
        catch
        {
            if (!File.Exists(Path.Combine(workspace.Path,".git")))
                Atomic(() => new ProjectPreferenceRepository(Db).ForgetWorkspace(workspace.Id));
            throw;
        }
        return workspace;
    }
}
