using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class WorkspaceDocumentRepository(StoreSession db)
{
    private const string TopicDocumentRows = """
        FROM inbox i LEFT JOIN windows s ON s.id=i.source LEFT JOIN topics st ON st.id=s.topic_id
        WHERE (i.topic_id=$p0 OR s.topic_id=$p0) AND (i.document=1 OR i.document_ref IS NOT NULL)
        """;

    internal TopicDocument[] WorkspaceDocuments(string topic)
    {
        new ProjectPreferenceRepository(db).RegisteredProject(new TopicRepository(db).Topic(topic).Project);
        string handoffs = new StorageDirectoryRepository(db).Handoffs;
        return db.Read("SELECT i.id,i.document,coalesce(i.document_ref,i.id) " + TopicDocumentRows + " ORDER BY i.rowid DESC",
            row => {
                string reference = row.GetString(2);
                string path = row.GetBoolean(1) ? StorageDirectoryRepository.DocumentPath(handoffs, reference) : reference;
                return new TopicDocument(row.GetString(0), Path.GetFileName(path), path);
            }, topic).DistinctBy(x => x.Path, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();
    }

    internal string WorkspaceDocument(string topic, string id)
    {
        new ProjectPreferenceRepository(db).RegisteredProject(new TopicRepository(db).Topic(topic).Project);
        var item = db.Read("SELECT i.document,coalesce(i.document_ref,i.id),s.project,st.folder " + TopicDocumentRows + " AND i.id=$p1",
            row => new { Managed = row.GetBoolean(0), Reference = row.GetString(1), Project = Optional(row,2), Folder = Optional(row, 3) },
            topic, id).SingleOrDefault() ?? throw new WorkbenchError("该文档不属于当前话题", WorkbenchFailure.Forbidden);
        return item.Managed ? StorageDirectoryRepository.DocumentPath(new StorageDirectoryRepository(db).Handoffs, item.Reference) : HandoffRepository.ProjectMarkdown(item.Project ?? throw new WorkbenchError("找不到文档来源项目"), item.Folder, item.Reference);
    }
}
