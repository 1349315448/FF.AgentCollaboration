using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    internal (List<AgentWindow> Agents,Dictionary<string,List<InboxItem>> Items,HashSet<string> Mergeable)
        SnapshotInboxes() =>
        ReadSnapshot(() => new DeliveryBatchRepository(Db).SnapshotInboxes());
}
