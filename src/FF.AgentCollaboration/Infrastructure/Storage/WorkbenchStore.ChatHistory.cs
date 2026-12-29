using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Shared;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private List<ChatHistoryRepository.ChatRow> ChatRecords(string topic, string? before, string? exact, int limit, string[]? changes = null,
        bool ownTopicOnly = false, string? query = null, string? sender = null) =>
        ReadSnapshot(() => new ChatHistoryRepository(Db).ChatRecords(topic, before, exact, limit, changes, ownTopicOnly, query, sender));

    internal TopicChatPage ListTopicChat(string grant,TopicChatQuery input) =>
        ReadSnapshot(() => new ChatHistoryRepository(Db).ListTopicChat(grant, input));

    internal string? UserChatReceipt(string topic,string requestId,string target) => ReadSnapshot(() =>
    {
        var post=new ChatPostRepository(Db).UserChatRequest(topic,requestId);
        return post!=null && new ChatHistoryRepository(Db).Receipts(post,topic,InboxItem.ChatUser)
            is [{Target:var actual}] && actual==target ? post : null;
    });

    internal ChatPost[] ChatHistory(string topic, string? before = null, string[]? changes = null, bool canDecide = false) =>
        Atomic(() => new ChatHistoryRepository(Db).ChatHistory(topic, before, changes, canDecide));

    private ChatReceipt[] Receipts(string message,string topic,string origin) =>
        ReadSnapshot(() => new ChatHistoryRepository(Db).Receipts(message, topic, origin));

    private ChatHistoryRepository.ChatFileEntry[] ChatFiles(ChatHistoryRepository.ChatRow row,string topic) =>
        ReadSnapshot(() => new ChatHistoryRepository(Db).ChatFiles(row, topic));

    internal (string Path,string Name) ChatFile(string topic,string message,string key) =>
        ReadSnapshot(() => new ChatHistoryRepository(Db).ChatFile(topic, message, key));

    internal ChatForwardSource ForwardSource(string topic,string message) =>
        Atomic(() => new ChatHistoryRepository(Db).ForwardSource(topic, message));
}
