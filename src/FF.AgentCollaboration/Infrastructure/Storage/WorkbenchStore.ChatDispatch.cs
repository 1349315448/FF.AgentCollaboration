using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private ChatHistoryRepository.ChatRow OwnOrdinaryPost(string topic,string post) =>
        Atomic(() => new ChatDispatchRepository(Db).OwnOrdinaryPost(topic, post));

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
                if (paths.Any(path=>!File.Exists(path))) throw ChatDispatchRepository.MissingChatFile();
                var source=new ChatPostRepository.ChatOrigin(row.Source,row.Sender,topicId,RegisteredProject(topic.Project));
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
                throw ChatDispatchRepository.MissingChatFile();
            var (path,name)=ChatFile(topic,post,key);
            if (!File.Exists(path)) throw ChatDispatchRepository.MissingChatFile();
            uploads.Add(new(name,ProjectFileBrowser.OpenVerified(path)));
            expires??=file.ExpiresAt;
        }
        return PostUserChat(topic,input with {Temporary=input.Temporary || expires.HasValue},uploads.ToArray(),reusedExpiry:expires,validateDispatch:validateDispatch);
    }

    private void DispatchRecipients(WorkbenchTopic topic,string post,ChatPostRepository.ChatOrigin source,ChatInput input,
        string[] targets,string body,string[] attachments,string[] uploaded,List<string> created) =>
        Atomic(() => new ChatDispatchRepository(Db).DispatchRecipients(topic, post, source, input, targets, body, attachments, uploaded, created));
}
