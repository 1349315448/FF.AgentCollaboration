using FF.AgentCollaboration.Application;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    internal const int PaneFileLimit = 20 * 1024 * 1024;

    internal void PostPaneMessage(string target,string id,string text,IReadOnlyList<ChatUpload> uploads)
    {
        if (uploads.Count > 20 || uploads.Any(file => file.Content.Length > PaneFileLimit))
            throw new WorkbenchError("每条消息最多 20 个附件，每个文件最多 20 MiB");
        string body = uploads.Count > 0 && string.IsNullOrWhiteSpace(text) ? "请查看附件" : WorkbenchInput.Text(text,"消息",120_000);
        bool AlreadySent() => Read("SELECT 1 FROM inbox WHERE id=$p0 AND target=$p1 AND source=$p2",
            r=>r.GetInt32(0),id,target,InboxItem.PaneUser).Count != 0;
        AgentWindow Recipient()
        {
            var window = Window(target);
            if (!window.Online || window.DedicatedReadOnly || Topic(window.TopicId).Status != "active")
                throw new WorkbenchError("请在进行中话题的在线可写窗格发送",WorkbenchFailure.Conflict);
            return window;
        }
        if (AlreadySent()) return;
        var recipient = Recipient();
        var created = new List<string>();
        var directories = new List<string>();
        bool retained = false;
        try
        {
            if (uploads.Count > 0)
            {
                var topic = Topic(recipient.TopicId);
                string records = WorkbenchKnowledge.PaneRecords(this,topic,recipient);
                string batch = Path.Combine(records,".attachments",DateTime.UtcNow.ToString("yyyy-MM-dd"),Guid.NewGuid().ToString("N"));
                KnowledgeFiles.EnsureDirectory(batch);
                directories.Add(batch);
                foreach (var upload in uploads)
                {
                    string category = Path.GetExtension(upload.Name).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".bmp" or ".avif" or ".svg" ? "images" : "files";
                    string directory = Path.Combine(batch,category);
                    KnowledgeFiles.EnsureDirectory(directory);
                    if (!directories.Contains(directory)) directories.Add(directory);
                    ChatUploadRepository.WriteUpload(directory,upload,created.Count,created);
                }
            }
            Atomic(() =>
            {
                if (AlreadySent()) return;
                var window = Recipient();
                var source = new ChatPostRepository.ChatOrigin(InboxItem.PaneUser,"工作台用户",window.TopicId,RegisteredProject(LogicalProject(window.Project)));
                MarkInterruptTakeover(target);
                EnqueueLocal(source,window,body,[],null,null,false,null,true,created,created.ToArray(),id);
                retained = true;
            });
        }
        catch { retained = false; throw; }
        finally
        {
            if (!retained)
            {
                foreach (string path in created) File.Delete(path);
                foreach (string directory in directories.AsEnumerable().Reverse()) Directory.Delete(directory);
            }
        }
    }
}
