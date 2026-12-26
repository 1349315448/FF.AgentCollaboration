using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed record PeerHumanChat(string Id, string Text);
internal sealed record PeerHumanReceipt(bool Delivered);
internal sealed record HumanChatDispatch(string Remote, string Id, string Text, bool Receipt);

internal sealed partial class WorkbenchStore
{
    private void InitializePeerChat() => Exec("""
        CREATE TABLE IF NOT EXISTS fed_chat_outbox(
            id TEXT PRIMARY KEY, remote TEXT NOT NULL, leader TEXT NOT NULL, body TEXT NOT NULL,
            direction TEXT NOT NULL, state TEXT NOT NULL DEFAULT 'pending', next_try INTEGER NOT NULL DEFAULT 0,
            chat_to TEXT
        );
        CREATE TABLE IF NOT EXISTS fed_chat_received(
            grant_id TEXT NOT NULL,id TEXT NOT NULL,body TEXT NOT NULL,PRIMARY KEY(grant_id,id)
        );
        """);

    internal object AcceptHumanChat(string token,string node,PeerHumanChat message) =>
        Atomic(() => new PeerChatRepository(Db).AcceptHumanChat(token, node, message));

    internal void ConfirmHumanChat(string token,string node,string delivery,bool delivered) =>
        Atomic(() => new PeerChatRepository(Db).ConfirmHumanChat(token, node, delivery, delivered));

    internal HumanChatDispatch[] HumanChatDispatches() =>
        ReadSnapshot(() => new PeerChatRepository(Db).HumanChatDispatches());

    internal void VerifyHumanChatSender(HumanChatDispatch item) =>
        ReadSnapshot(() => new PeerChatRepository(Db).VerifyHumanChatSender(item));

    internal void FinishHumanChat(string id,string state) =>
        Atomic(() => new PeerChatRepository(Db).FinishHumanChat(id, state));
}
