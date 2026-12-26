using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class ChatPostRepository(StoreSession db)
{
    internal sealed record ChatOrigin(string Id, string Name, string Topic, string Project)
    {
        internal static ChatOrigin From(AgentWindow window) => new(window.Id, window.Name, window.TopicId, window.Project);
    }

    internal void SaveChat(string id, ChatOrigin source, string body, string[] attachments, string? replyTo = null, string? requestId = null,
        string? forwardedFrom = null) =>
        db.Exec("INSERT INTO chat_post(id,topic,source,sender,project,body,files,reply_to,request_id,forwarded_from) VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p9)",
            id,source.Topic,source.Id,source.Name,source.Project,body,JsonSerializer.Serialize(attachments),replyTo,requestId,forwardedFrom);

    internal void LinkChat(string id, string post, string topic, string target, string name, bool remote = false) =>
        db.Exec("INSERT INTO chat_delivery(id,post,topic,target,name,remote) VALUES($p0,$p1,$p2,$p3,$p4,$p5)",
            id,post,topic,target,name,remote);

    internal string? UserChatRequest(string topic,string requestId) => db.Read(
        "SELECT id FROM chat_post WHERE topic=$p0 AND source=$p1 AND request_id=$p2",
        row=>row.GetString(0),topic,InboxItem.ChatUser,requestId).SingleOrDefault();

    internal List<(string Topic,long Revision)> ChatChanges(long since) => db.Read(
        "SELECT topic,revision FROM chat_revision WHERE revision>$p0 ORDER BY revision",
        row=>(row.GetString(0),row.GetInt64(1)),since);
}
