using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Infrastructure;

// 窗格附件和知识文档共用同一份项目目录映射，短编号冲突时禁止猜测归属。
internal sealed class WorkbenchKnowledge
{
    internal const string Disabled = "disabled";
    internal const string AgentCollection = "agents";
    internal const string TopicCollection = "topics";

    private readonly KnowledgeFiles files;
    private readonly ILookup<string, WorkbenchTopic> topics;
    private readonly ILookup<string, (string Id, string Name, string TopicId, string Project)> agents;

    internal WorkbenchKnowledge(WorkbenchStore db, string project, KnowledgeFiles files)
    {
        this.files = files;
        topics = db.Topics().Where(t => ProjectFolders.Same(t.Project, project)).ToLookup(t => t.Id[..6], StringComparer.OrdinalIgnoreCase);
        agents = db.KnowledgeMembers().Where(w => ProjectFolders.Same(w.Project, project)).ToLookup(w => w.Id[..6], StringComparer.OrdinalIgnoreCase);
    }

    internal IEnumerable<WorkbenchTopic> Topics => topics.SelectMany(group => group);
    internal WorkbenchTopic? FindTopic(string id) => topics[id[..6]].FirstOrDefault(t => t.Id == id);

    internal string TopicDirectory(string id, string name) =>
        Directory(TopicCollection, id, name, topics[id[..6]].Skip(1).Any(), create: false);
    internal string AgentDirectory(string id, string name, bool create = false) =>
        Directory(AgentCollection, id, name, agents[id[..6]].Skip(1).Any(), create);

    private string Directory(string collection, string id, string name, bool ambiguous, bool create)
    {
        if (ambiguous)
            throw new WorkbenchError("知识库短编号重复，需要用户核对目录归属", WorkbenchFailure.Conflict);
        return files.ScopeDirectory(collection, id, name, create);
    }

    // 路径决定权限。用户可编辑的 Frontmatter 不能改变文档的作用域或窗口归属。
    internal (string Scope, string? TopicId, string? AgentId)? Identify(string path)
    {
        string[] parts = path.Split('/');
        if (parts.Length >= 2 && parts[0].Equals("project", StringComparison.OrdinalIgnoreCase)) return ("project", null, null);
        if (parts.Length < 3 || parts[1].Length < 8 || parts[1][^7] != '-') return null;
        string suffix = parts[1][^6..];
        if (!suffix.All(Uri.IsHexDigit)) return null;
        if (parts[0].Equals(TopicCollection, StringComparison.OrdinalIgnoreCase))
        {
            var matches = topics[suffix].Take(2).ToArray();
            return ("topic", matches.Length == 1 ? matches[0].Id : null, null);
        }
        if (parts[0].Equals(AgentCollection, StringComparison.OrdinalIgnoreCase))
        {
            var matches = agents[suffix].Take(2).ToArray();
            return matches.Length == 1 ? ("agent", matches[0].TopicId, matches[0].Id) : ("agent", null, null);
        }
        return null;
    }

    internal static string PaneRecords(WorkbenchStore db, WorkbenchTopic topic, AgentWindow window)
    {
        if (db.KnowledgeMode(db.RegisteredProject(topic.Project)) == Disabled)
            return Path.Combine(db.DataDirectory,"records",topic.Id,window.Id);
        var files = new KnowledgeFiles(topic.Project,db.DataDirectory);
        var scope = new WorkbenchKnowledge(db,topic.Project,files);
        string owner = scope.AgentDirectory(window.Id,window.Name).Split('/')[1];
        return Path.Combine(files.Root,scope.TopicDirectory(topic.Id,topic.Name),"records",owner);
    }
}
