using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed record TopicDocument(string Id, string Name, string Path);

internal sealed partial class WorkbenchStore
{
    internal TopicDocument[] WorkspaceDocuments(string topic) =>
        ReadSnapshot(() => new WorkspaceDocumentRepository(Db).WorkspaceDocuments(topic));

    internal string WorkspaceDocument(string topic, string id) =>
        ReadSnapshot(() => new WorkspaceDocumentRepository(Db).WorkspaceDocument(topic, id));
}
