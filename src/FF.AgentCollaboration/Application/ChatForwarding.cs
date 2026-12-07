using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Application;

internal sealed class ChatForwarding(WorkbenchStartup startup,WorkbenchEvents events)
{
    internal string Send(string topic,string message,ChatForwardInput input)
    {
        topic=WorkbenchInput.Id(topic);
        string requestId=WorkbenchInput.Id(input.RequestId);
        if (input.Targets is not {Length:>0} && input.HumanPeer==null)
            throw new WorkbenchError("请选择转发收件人");
        using var db=new WorkbenchStore(startup.Root);
        if (db.Topic(topic).Status!="active")
            throw new WorkbenchError("请先重新打开这个话题",WorkbenchFailure.Conflict);
        var original=db.ForwardSource(topic,message);
        if (db.UserChatRequest(topic,requestId) is { } sent) return sent;
        var uploads=new List<ChatUpload>();
        try
        {
            foreach (string key in original.FileKeys)
            {
                var (path,name)=db.ChatFile(topic,original.Id,key);
                uploads.Add(new(name,ProjectFileBrowser.OpenVerified(path)));
            }
            string? note=string.IsNullOrWhiteSpace(input.Note) ? null : WorkbenchInput.Text(input.Note,"转发附言",4000);
            var forwarded=note==null ? original : original with { Text=$"【转发附言】{note}\n\n【转发原文】\n{original.Text}" };
            if (forwarded.Text.Length > 120_000) throw new WorkbenchError("转发内容超过上限");
            var outgoing=new ChatInput(null,input.Targets,null,HumanPeer:input.HumanPeer,
                Temporary:original.ExpiresAt.HasValue,RequestId:requestId);
            string id=db.PostUserChat(topic,outgoing,uploads.ToArray(),forwarded);
            events.Changed();
            return id;
        }
        finally
        {
            foreach (var file in uploads) file.Content.Dispose();
        }
    }
}
