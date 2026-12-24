using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private ChatRow OwnOrdinaryPost(string topic,string post)
    {
        var row=ChatRecords(topic,null,post,1,ownTopicOnly:true).SingleOrDefault()
            ?? throw new WorkbenchError("当前小组没有这条消息",WorkbenchFailure.NotFound);
        if (row.Kind!="post" || row.Source!=InboxItem.ChatUser || row.GroupIncoming || !row.IsOrdinary ||
            Confirmations(topic,[post]).ContainsKey(post) || UpdateApprovals([post])[post].Any())
            throw new WorkbenchError("只能操作自己发送的普通群聊消息",WorkbenchFailure.Forbidden);
        return row;
    }

    internal void DispatchUserChat(string topicId,string post,ChatDispatchInput input)
    {
        string request=WorkbenchInput.Id(input.RequestId);
        var targets=(input.Targets??[]).Select(WorkbenchInput.Id).Distinct().ToArray();
        if (targets.Length>50 || targets.Length==0 && input.HumanPeer==null)
            throw new WorkbenchError("请选择 1 至 50 位收件人");
        var created=new List<string>();
        try
        {
            Atomic(() =>
            {
                var row=OwnOrdinaryPost(topicId,post);
                if (Read("SELECT 1 FROM chat_post WHERE id=$p0 AND dispatch_request=$p1",_=>true,post,request).Any()) return;
                var topic=Topic(topicId);
                if (topic.Status!="active") throw new WorkbenchError("请先重新打开这个话题",WorkbenchFailure.Conflict);
                if (Exec("""
                    UPDATE chat_post SET dispatch_request=$p1 WHERE id=$p0 AND dispatch_request IS NULL
                      AND NOT EXISTS(SELECT 1 FROM chat_delivery WHERE post=$p0)
                    """,post,request)!=1)
                    throw new WorkbenchError("这条消息已有收件人，请刷新查看回执",WorkbenchFailure.Conflict);
                var files=ChatFiles(row,topicId);
                var paths=files.Select(file=>ChatFile(topicId,post,file.Key).Path).ToArray();
                if (paths.Any(path=>!File.Exists(path))) throw MissingChatFile();
                var source=new ChatOrigin(row.Source,row.Sender,topicId,RegisteredProject(topic.Project));
                var delivery=new ChatInput(row.Body,targets,null,HumanPeer:input.HumanPeer,Temporary:files.Any(f=>f.ExpiresAt!=null));
                DispatchRecipients(topic,post,source,delivery,targets,row.Body,
                    paths.Where(p=>!ChatUploadPath(post,p)).ToArray(),paths.Where(p=>ChatUploadPath(post,p)).ToArray(),created);
            });
        }
        catch
        {
            foreach (string path in created) File.Delete(path);
            throw;
        }
    }

    private static WorkbenchError MissingChatFile() => new("原附件已过期或已清理，请先移除失效附件，再重新选择或发送。",WorkbenchFailure.Conflict);

    internal string ReuseChatAttachments(string topic,ChatInput input,List<ChatUpload> uploads,Action? validateDispatch=null)
    {
        string post=WorkbenchInput.Id(input.ReuseFrom);
        string request=WorkbenchInput.Id(input.RequestId);
        if (UserChatRequest(topic,request) is { } sent) return sent;
        var row=OwnOrdinaryPost(topic,post);
        var receipts=Receipts(post,topic,topic);
        if (receipts.Length==0 || receipts.Any(r=>r.Delivery!="cancelled"))
            throw new WorkbenchError("只能复用已全部撤回的消息附件",WorkbenchFailure.Forbidden);
        var keys=input.AttachmentKeys;
        if (keys is not {Length:>0 and <=20} || keys.Distinct().Count()!=keys.Length)
            throw new WorkbenchError("请选择要保留的原附件");
        var files=ChatFiles(row,topic).ToDictionary(file=>file.Key);
        long? expires=null;
        foreach (string key in keys)
        {
            if (key==null || !files.TryGetValue(key,out var file) || file.ExpiresAt<=DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                throw MissingChatFile();
            var (path,name)=ChatFile(topic,post,key);
            if (!File.Exists(path)) throw MissingChatFile();
            uploads.Add(new(name,ProjectFileBrowser.OpenVerified(path)));
            expires??=file.ExpiresAt;
        }
        return PostUserChat(topic,input with {Temporary=input.Temporary || expires.HasValue},uploads.ToArray(),reusedExpiry:expires,validateDispatch:validateDispatch);
    }

    private void DispatchRecipients(WorkbenchTopic topic,string post,ChatOrigin source,ChatInput input,
        string[] targets,string body,string[] attachments,string[] uploaded,List<string> created)
    {
        string topicId=topic.Id;
        var remotes = RemoteCapsules().Where(r => r.TopicId == topicId && r.Status == "approved").ToDictionary(r => r.Id);
        var groups=GroupRecipients(topicId).ToDictionary(member=>member.Key);
        var local = targets.Where(id => !remotes.ContainsKey(id) && !groups.ContainsKey(id)).Select(Window).ToArray();
        foreach (var agent in local)
            if (!GroupRoute(topic,null,agent))
                throw new WorkbenchError("当前收件 Agent 不在可联系范围内",WorkbenchFailure.Forbidden);
        if (input.HumanPeer != null && (targets.Length != 0 || attachments.Length + uploaded.Length != 0 || body.Length > 8000))
            throw new WorkbenchError("联系对端用户时发送 8000 字以内的文本");
        string? hint = input.RequestReply
            ? $"请用 FF.AgentCollaboration agent send-to-agent 向 {InboxItem.ChatUserAddress} 回报最终结果，replyTo 填本条 MSG_ID。"
            : null;
        foreach (var agent in local)
            DeliverLocalChat(post,source,agent,body,attachments,hint,created,uploaded);
        foreach (var remote in targets.Where(remotes.ContainsKey).Select(id => remotes[id]))
            QueueChatRemote(post,topic,remote,body,input.RequestReply,[..attachments,..uploaded],input.Temporary);
        foreach (string id in targets.Where(groups.ContainsKey))
            QueueGroupMessage(groups[id],source,post,body,[..attachments,..uploaded],expectsReply:input.RequestReply,temporary:input.Temporary);
        if (input.HumanPeer != null) QueueHumanChat(post,topic,input.HumanPeer,body);
    }
}
