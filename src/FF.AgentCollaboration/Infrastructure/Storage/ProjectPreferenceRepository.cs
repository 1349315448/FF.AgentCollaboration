using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class ProjectPreferenceRepository(StoreSession db)
{
    internal string MentionShortcut() =>
        db.Read("SELECT value FROM settings WHERE key='mention_shortcut'", row => row.GetString(0)).SingleOrDefault()
        ?? MentionKey.Default;

    internal string SaveMentionShortcut(string? chord)
    {
        var value = MentionKey.Validate(chord);
        if (value == MentionKey.Default) db.Exec("DELETE FROM settings WHERE key='mention_shortcut'");
        else db.Exec("INSERT INTO settings VALUES('mention_shortcut',$p0) ON CONFLICT(key) DO UPDATE SET value=excluded.value", value);
        return value;
    }

    internal string? ProjectSetting() => db.Read("SELECT value FROM settings WHERE key='project'", row => row.GetString(0)).SingleOrDefault();

    internal (string? Current, string[] Paths) ProjectList(IEnumerable<string>? associated = null)
    {
        string? selected = ProjectSetting();
        associated ??= db.Read("SELECT project FROM topics WHERE deleted_at IS NULL UNION ALL SELECT project FROM windows WHERE closed=0", row => row.GetString(0));
        var workspaces=TaskWorkspaces().Select(item=>item.Path).ToHashSet(ProjectFolders.Comparer);
        var paths = Projects((selected == null ? associated : associated.Prepend(selected)).Where(path=>!workspaces.Contains(path)));
        return (paths.FirstOrDefault(path => ProjectFolders.Same(path, selected)) ?? paths.FirstOrDefault(), paths);
    }

    private string[] SavedProjects()
    {
        string? saved = db.Read("SELECT value FROM settings WHERE key='projects'", row => row.GetString(0)).SingleOrDefault();
        return saved == null ? [] : JsonSerializer.Deserialize<string[]>(saved) ?? [];
    }

    internal string RegisteredProject(string requested)
    {
        if (string.IsNullOrWhiteSpace(requested) || !Path.IsPathFullyQualified(requested) || requested.StartsWith(@"\\") || requested.StartsWith("//"))
            throw new WorkbenchError("请选择工作台中的本地项目", WorkbenchFailure.Forbidden);
        string canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(requested));
        return ProjectList().Paths.FirstOrDefault(path => ProjectFolders.Same(path, canonical))
        ?? throw new WorkbenchError("项目尚未添加或已移除", WorkbenchFailure.Forbidden);
    }

    // [T13] 已打开的选项卡按用户顺序排在前面；话题和未关闭窗口补齐旧库中的项目。
    private string[] Projects(IEnumerable<string> candidates)
    {
        var removed = db.Read("SELECT value FROM settings WHERE key GLOB 'removed_project:*'", row => row.GetString(0));
        return SavedProjects().Concat(candidates).Where(path => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path))
            .Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
            .Except(removed, ProjectFolders.Comparer)
            .Where(Directory.Exists).ToArray();
    }

    internal void RemoveProject(string project)
    {
        // 保留话题、窗口与磁盘原件，同时阻止旧话题的项目路径被重新补回侧栏。
        db.Exec("INSERT OR REPLACE INTO settings(key,value) VALUES($p0,$p1)", RemovedProjectKey(project), project);
        var remaining = SavedProjects().Where(path => !ProjectFolders.Same(path, project));
        db.Exec("UPDATE settings SET value=$p0 WHERE key='projects'", JsonSerializer.Serialize(remaining));
        if (ProjectFolders.Same(ProjectSetting(), project))
            db.Exec("DELETE FROM settings WHERE key='project'");
    }

    private static string RemovedProjectKey(string path) => "removed_project:" + (OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path);

    internal void SaveProject(string project)
    {
        db.Exec("DELETE FROM settings WHERE key=$p0", RemovedProjectKey(project));
        string[] tabs = Projects([ProjectSetting() ?? project, project]);
        db.Exec("""
            INSERT INTO settings(key,value) VALUES('project',$p0),('projects',$p1)
            ON CONFLICT(key) DO UPDATE SET value=excluded.value
            """, project, JsonSerializer.Serialize(tabs));
    }

    // [T02] 每个引擎单独保存自定义清单。移除配置即恢复本版本核实过的原生指令。
    internal List<Shortcut> Shortcuts(string engine)
    {
        string key = "shortcuts." + EngineNames.Require(engine);
        var saved = db.Read("SELECT value FROM settings WHERE key=$p0", row => row.GetString(0), key).SingleOrDefault();
        if (saved != null) return JsonSerializer.Deserialize<List<Shortcut>>(saved)!;
        return ShortcutCommands.Defaults(engine);
    }

    internal List<Shortcut> ChangeShortcuts(string engine, ChangeShortcut change)
    {
        var items = Shortcuts(engine);
        string key = "shortcuts." + engine;
        if (change.Action == "reset")
        {
            db.Exec("DELETE FROM settings WHERE key=$p0", key);
            items = Shortcuts(engine);
            return items;
        }
        ShortcutCommands.Apply(items, change);
        db.Exec("INSERT INTO settings VALUES($p0,$p1) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
            key, JsonSerializer.Serialize(items));
        return items;
    }

    internal List<TaskWorkspace> TaskWorkspaces() => db.Read(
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

    internal void AddWorkspace(TaskWorkspace workspace) =>
        db.Exec("INSERT INTO task_workspaces VALUES($p0,$p1,$p2,$p3,$p4,$p5)",
            workspace.Id,workspace.Name,workspace.Topic,workspace.Project,workspace.Path,workspace.Branch);

    internal void ForgetWorkspace(string id) =>
        db.Exec("DELETE FROM task_workspaces WHERE id=$p0",id);
}
