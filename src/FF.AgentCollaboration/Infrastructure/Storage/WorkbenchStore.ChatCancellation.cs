using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    internal ChatCancelResult CancelUserChat(string topic,string post) =>
        Atomic(() => new ChatCancellationRepository(Db).CancelUserChat(topic, post));
}
