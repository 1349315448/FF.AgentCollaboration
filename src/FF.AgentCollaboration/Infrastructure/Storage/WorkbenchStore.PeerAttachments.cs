using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    internal object QueuePeerAttachments(string grant, string? address, string? text, string? original, string[] paths)
    {
        var caller = Caller(grant);
        RequireExternalLeader(caller);
        if (DedicatedReader(caller.Id)) throw new WorkbenchError("专用审阅 Agent 不能发送项目附件", WorkbenchFailure.Forbidden);
        if (paths.Length is < 1 or > 20) throw new WorkbenchError("请选择 1 至 20 个项目附件");
        if ((address != null) == (original != null)) throw new WorkbenchError("请选择收件 Agent 或提供要补附件的原消息 ID");
        string? messageId = original == null ? null : WorkbenchInput.Id(original);
        string target = messageId != null
            ? Read("SELECT remote FROM fed_outbox WHERE id=$p0 AND window_id=$p1 AND state='accepted' AND attach_to IS NULL",
                r => r.GetString(0), messageId, caller.Id).SingleOrDefault()
                ?? throw new WorkbenchError("只能向本 Agent 已送达的原消息补加附件", WorkbenchFailure.Forbidden)
            : RemoteAddress(caller, WorkbenchInput.Text(address, "收件 Agent", 160))?.Id
                ?? throw new WorkbenchError("请选一个已授权的外部 Agent");
        var browser = new ProjectFileBrowser(caller.Project);
        var attachments = new List<OutgoingAttachment>();
        long total = 0;
        foreach (string relative in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string path = browser.Resolve(relative);
            string name = SafePeerName(Path.GetFileName(path), outgoing:true);
            using var file = ProjectFileBrowser.OpenVerified(path);
            if (file.Length > PeerAttachmentLimit(name) || (total += file.Length) > 20L * 1024 * 1024)
                throw new WorkbenchError("单次发送的附件总量不得超过 20 MiB，Markdown 仍限 1 MiB");
            var bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            PeerFileRepository.ValidatePeerBytes(name, bytes);
            attachments.Add(new(Guid.NewGuid().ToString("N"), name, bytes));
        }
        string body = messageId == null ? WorkbenchInput.Text(text, "消息", 8000) : "补充附件";
        CompliancePolicy.RequireNoPlaintextSecret(body, "message", "附件未发送");
        string id = Guid.NewGuid().ToString("N");
        string status = "";
        Atomic(() =>
        {
            RequireExternalLeader(Caller(grant));
            var queued = Read("""
                SELECT count(*),coalesce(sum(coalesce(f.disk_size,length(f.content))),0)
                FROM fed_send_file f JOIN fed_outbox o ON o.id=f.dispatch WHERE o.state IN ('awaiting_user','pending','sending')
                """, r => (r.GetInt64(0), r.GetInt64(1))).Single();
            if (queued.Item1 + attachments.Count > 250 || queued.Item2 + total > 100L * 1024 * 1024)
                throw new WorkbenchError("待发送附件已达到容量上限，请先处理待审请求");
            var recipient = RemoteRecipients(caller.TopicId, caller.Id).FirstOrDefault(r => r.Id == target)
                ?? throw new WorkbenchError("外部授权已失效", WorkbenchFailure.Forbidden);
            status = AttachmentPermission(caller.Id) ? "pending" : "awaiting_user";
            Exec("INSERT INTO fed_outbox(id,remote,window_id,body,state,expects_reply,attach_to) VALUES($p0,$p1,$p2,$p3,$p4,0,$p5)",
                id, target, caller.Id, body, status, messageId);
            foreach (var file in attachments)
                Exec("INSERT INTO fed_send_file(id,dispatch,name,content) VALUES($p0,$p1,$p2,$p3)", file.Id, id, file.Name, file.Content);
            if (messageId == null)
                Mail(caller.TopicId, "outgoing", caller.Id, target, recipient.AgentName + " · " + recipient.NodeName, body, taskId:id);
        });
        return new { id, status = status == "pending" ? "queued" : status };
    }

    internal List<PeerAttachmentApproval> AttachmentApprovals() =>
        ReadSnapshot(() => new PeerAttachmentRepository(Db).AttachmentApprovals());

    internal bool AttachmentPermission(string window) =>
        ReadSnapshot(() => new PeerAttachmentRepository(Db).AttachmentPermission(window));

    internal void RevokeAttachmentPermission(string window) =>
        Atomic(() => new PeerAttachmentRepository(Db).RevokeAttachmentPermission(window));

    internal void DecideAttachment(string request, string action) =>
        Atomic(() => new PeerAttachmentRepository(Db).DecideAttachment(request, action));

    internal List<OutgoingAttachment> OutgoingAttachments(string dispatch) =>
        ReadSnapshot(() => new PeerAttachmentRepository(Db).OutgoingAttachments(dispatch));

    private object ReceiveSupplement(PeerGrant grant, PeerMessage input, string? sender) =>
        Atomic(() => new PeerAttachmentRepository(Db).ReceiveSupplement(grant, input, sender));

    internal object MailAttachments(long seq) =>
        ReadSnapshot(() => new PeerAttachmentRepository(Db).MailAttachments(seq));

    internal (string Name,Stream Content) MailAttachment(long seq, string id) =>
        ReadSnapshot(() => new PeerAttachmentRepository(Db).MailAttachment(seq, id));
}
