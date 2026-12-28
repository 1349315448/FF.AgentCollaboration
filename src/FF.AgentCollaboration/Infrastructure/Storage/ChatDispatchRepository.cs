using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class ChatDispatchRepository(StoreSession db)
{
    internal string DeliverLocalChat(string post,ChatPostRepository.ChatOrigin source,AgentWindow target,string text,IReadOnlyList<string> attachments,
        string? hint,List<string> created,IReadOnlyList<string>? uploaded=null,string? replyPolicy=null)
    {
        var item=new HandoffRepository(db).EnqueueLocal(source,target,text,attachments,hint,null,false,null,true,created,uploaded,replyPolicy:replyPolicy);
        new ChatPostRepository(db).LinkChat(item.Id,post,target.TopicId,target.Id,target.Name);
        return item.Id;
    }

    private void QueueChatRemote(string post, WorkbenchTopic topic, RemoteCapsule remote, string body, bool reply,string[] files,bool temporary)
    {
        string id = Guid.NewGuid().ToString("N");
        string text = "来自工作台用户：" + body;
        string? filename = null;
        byte[]? data = null;
        if (System.Text.Encoding.UTF8.GetByteCount(text) > 2048)
        {
            filename = "handoff.md";
            data = System.Text.Encoding.UTF8.GetBytes(text);
            text = text[..Math.Min(text.Length,220)] + "…";
        }
        db.Exec("INSERT INTO fed_outbox(id,remote,window_id,body,name,content,expects_reply) VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6)",
            id,remote.Id,InboxItem.ChatUser,text,filename,data,reply);
        new GroupFileRepository(db).QueueGroupFiles(id,post,files,temporary);
        new PeerMailRepository(db).Mail(topic.Id,"outgoing",InboxItem.ChatUser,remote.Id,remote.AgentName + " · " + remote.NodeName,text,taskId:id);
        new ChatPostRepository(db).LinkChat(id,post,topic.Id,remote.Id,remote.AgentName,true);
    }

    internal InboxItem PostToUserChat(string grant, string? reference, string body, string[] files, string? document, bool final,
        bool sameTopicOnly)
    {
        string post = Guid.NewGuid().ToString("N");
        string? path = null;
        var source = new WindowRepository(db).Caller(grant);
        var topic = new TopicRepository(db).Topic(source.TopicId);
        var task = reference == null ? null : new TaskReceiptRepository(db).ReceivedTaskFor(source.Id,reference);
        string? replyPost = null;
        string destination = topic.Id;
        if (task != null)
        {
            if (task.Source is not (InboxItem.ChatUser or InboxItem.ScheduleSource))
                throw new WorkbenchError("原消息的发件人不是工作台用户",WorkbenchFailure.Forbidden);
            (replyPost,destination) = db.Read("SELECT p.id,p.topic FROM chat_post p JOIN chat_delivery d ON d.post=p.id WHERE d.id=$p0",
                row => (row.GetString(0),row.GetString(1)), task.Id).Single();
            if (sameTopicOnly && (destination != topic.Id || source.DedicatedReadOnly))
                throw new WorkbenchError("只能回复当前小组的用户消息",WorkbenchFailure.Forbidden);
            if (destination != topic.Id && !new ChatLinkRepository(db).GroupRoute(new TopicRepository(db).Topic(destination),null,source))
                throw new WorkbenchError("当前小组已不能跨组回信",WorkbenchFailure.Forbidden);
        }
        else if (topic.Status != "active" || new PeerAccessRepository(db).DedicatedReader(source.Id))
            throw new WorkbenchError("当前 Agent 无法主动向本组交付成果",WorkbenchFailure.Forbidden);
        path = document == null ? null : HandoffRepository.ProjectMarkdown(source.Project,topic.Folder,document);
        var attachment = files.Select(file => ProjectFolders.Attachment(source.Project,file)).ToArray();
        var origin = ChatPostRepository.ChatOrigin.From(source);
        new ChatPostRepository(db).SaveChat(post,origin,body,path == null ? attachment : [path,..attachment],replyPost);
        new AlertRepository(db).RecordAlert(post,"reply",source.Name);
        if (destination != topic.Id)
            new ChatPostRepository(db).LinkChat(post,post,destination,InboxItem.ChatUser,"我");
        if (task != null)
        {
            new TaskReceiptRepository(db).ConfirmTaskDelivered(task.Id);
            if (task.ExpectsReply || task.Source==InboxItem.ScheduleSource) new TaskReceiptRepository(db).RecordTaskReply(task,final);
        }
        return new(post,InboxItem.ChatUser,"",body,[],path,null,"delivered");
    }

    internal ChatHistoryRepository.ChatRow OwnOrdinaryPost(string topic,string post)
    {
        var row=new ChatHistoryRepository(db).ChatRecords(topic,null,post,1,ownTopicOnly:true).SingleOrDefault()
            ?? throw new WorkbenchError("当前小组没有这条消息",WorkbenchFailure.NotFound);
        if (row.Kind!="post" || row.Source!=InboxItem.ChatUser || row.GroupIncoming || !row.IsOrdinary ||
            new ConfirmationRepository(db).Confirmations(topic,[post]).ContainsKey(post) || new UpdateAuthorizationRepository(db).UpdateApprovals([post])[post].Any())
            throw new WorkbenchError("只能操作自己发送的普通群聊消息",WorkbenchFailure.Forbidden);
        return row;
    }

    internal static WorkbenchError MissingChatFile() => new("原附件已过期或已清理，请先移除失效附件，再重新选择或发送。",WorkbenchFailure.Conflict);

    internal void DispatchRecipients(WorkbenchTopic topic,string post,ChatPostRepository.ChatOrigin source,ChatInput input,
        string[] targets,string body,string[] attachments,string[] uploaded,List<string> created)
    {
        string topicId=topic.Id;
        var remotes = new RemoteDirectoryRepository(db).RemoteCapsules().Where(r => r.TopicId == topicId && r.Status == "approved").ToDictionary(r => r.Id);
        var groups=new GroupRosterRepository(db).GroupRecipients(topicId).ToDictionary(member=>member.Key);
        var local = targets.Where(id => !remotes.ContainsKey(id) && !groups.ContainsKey(id)).Select(new WindowRepository(db).Window).ToArray();
        foreach (var agent in local)
            if (!new ChatLinkRepository(db).GroupRoute(topic,null,agent))
                throw new WorkbenchError("当前收件 Agent 不在可联系范围内",WorkbenchFailure.Forbidden);
        if (input.HumanPeer != null && (targets.Length != 0 || attachments.Length + uploaded.Length != 0 || body.Length > 8000))
            throw new WorkbenchError("联系对端用户时发送 8000 字以内的文本");
        string? hint = input.RequestReply ? "请回报最终结果。" + InboxItem.UserReplyGuide : null;
        foreach (var agent in local)
            DeliverLocalChat(post,source,agent,body,attachments,hint,created,uploaded);
        foreach (var remote in targets.Where(remotes.ContainsKey).Select(id => remotes[id]))
            QueueChatRemote(post,topic,remote,body,input.RequestReply,[..attachments,..uploaded],input.Temporary);
        foreach (string id in targets.Where(groups.ContainsKey))
            new GroupDispatchRepository(db).QueueGroupMessage(groups[id],source,post,body,[..attachments,..uploaded],expectsReply:input.RequestReply,temporary:input.Temporary);
        if (input.HumanPeer != null) new PeerChatRepository(db).QueueHumanChat(post,topic,input.HumanPeer,body);
    }
}
