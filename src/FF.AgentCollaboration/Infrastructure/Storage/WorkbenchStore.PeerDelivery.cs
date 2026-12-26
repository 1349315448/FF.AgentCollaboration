using System.Text;
using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void Mail(string topic, string kind, string source, string target, string label, string text, string? upload = null, string? taskId=null, string? replyTo=null) =>
        Atomic(() => new PeerMailRepository(Db).Mail(topic, kind, source, target, label, text, upload, taskId, replyTo));

    internal byte[] MailDocument(long seq) =>
        ReadSnapshot(() => new PeerMailRepository(Db).MailDocument(seq));

    internal string MailBody(long seq) =>
        ReadSnapshot(() => new PeerMailRepository(Db).MailBody(seq));

    internal bool DedicatedReader(string window) =>
        ReadSnapshot(() => new PeerAccessRepository(Db).DedicatedReader(window));

    internal string? CurrentPeerRequest(string window) =>
        ReadSnapshot(() => new PeerMailRepository(Db).CurrentPeerRequest(window));

    internal string ReadCurrentPeerDocument(string grant, string address) =>
        ReadSnapshot(() => new PeerMailRepository(Db).ReadCurrentPeerDocument(grant, address));

    internal void UploadBlocked(string owner, string reason) =>
        Atomic(() => new PeerMailRepository(Db).UploadBlocked(owner, reason));

    internal IEnumerable<RemoteCapsule> RemoteRecipients(string topic,string caller) =>
        ReadSnapshot(() => new RemoteDirectoryRepository(Db).RemoteRecipients(topic, caller));

    private void QueuePeerRequest(PeerGrant grant, PeerMessage input, string body) =>
        Atomic(() => new PeerMailRepository(Db).QueuePeerRequest(grant, input, body));

    private static async Task<string[]?> AuditSnapshot(string project, CancellationToken ct)
    {
        try { return await new GitWorkspaceService(project).DirtyEntries(ct); }
        catch (Exception e) when (!ct.IsCancellationRequested && e is WorkbenchError or IOException or UnauthorizedAccessException or OperationCanceledException or System.ComponentModel.Win32Exception)
        { return ["<audit-unavailable>"]; }
    }

    internal async Task BeginPeerAudit(string id, CancellationToken ct)
    {
        string? project = Read("""
            SELECT w.project FROM fed_incoming f JOIN fed_request r ON r.grant_id=f.grant_id AND r.id=f.request
            JOIN inbox i ON i.id=f.local JOIN windows w ON w.id=i.target
            WHERE f.local=$p0 AND f.baseline IS NULL AND f.audit_done=0 AND r.permission='read_only'
            """, r => r.GetString(0), id).SingleOrDefault();
        if (project == null) return;
        var baseline = await AuditSnapshot(project, ct);
        Exec("UPDATE fed_incoming SET baseline=$p1,audit_done=$p2 WHERE local=$p0 AND baseline IS NULL",
            id, baseline == null ? null : JsonSerializer.Serialize(baseline), baseline == null ? 2 : 0);
    }

    internal async Task<bool> CheckPeerAudits(Func<string, string> activity, CancellationToken ct)
    {
        bool published = false;
        foreach (var current in Read("SELECT f.local,i.target,f.active FROM fed_incoming f JOIN inbox i ON i.id=f.local WHERE f.active>0 AND i.acknowledged=0 AND i.work_state IS NOT 'working'",
            r => (Id: r.GetString(0), Target: r.GetString(1), Phase: r.GetInt32(2))))
        {
            string state = activity(current.Target);
            if (current.Phase == 1 && state == "working") Exec("UPDATE fed_incoming SET active=2 WHERE local=$p0 AND active=1", current.Id);
            else if (current.Phase == 2 && state == "idle") Exec("UPDATE fed_incoming SET active=0 WHERE local=$p0 AND active=2", current.Id);
        }
        var pending = Read("""
            SELECT f.local,i.target,w.project,w.topic_id,f.baseline,f.audit_done,
                   (i.work_state IN ('completed','replied') OR EXISTS(SELECT 1 FROM fed_event e WHERE e.grant_id=f.grant_id AND e.request_id=f.request AND e.kind='reply' AND e.final_reply IS NOT 0)),
                   i.work_state IS 'working'
            FROM fed_incoming f JOIN inbox i ON i.id=f.local JOIN windows w ON w.id=i.target
            WHERE f.baseline IS NOT NULL AND f.audit_done<2 AND i.acknowledged=0 AND i.state IN ('writing','delivered','delivery_uncertain')
            """, r => (Id: r.GetString(0), Target: r.GetString(1), Project: r.GetString(2), Topic: r.GetString(3), Before: r.GetString(4), Phase: r.GetInt32(5), Replied: !r.IsDBNull(6) && r.GetBoolean(6), InProgress: r.GetBoolean(7)));
        foreach (var row in pending)
        {
            var state = activity(row.Target);
            if (!row.Replied && state == "working" && row.Phase == 0) Exec("UPDATE fed_incoming SET audit_done=1 WHERE local=$p0", row.Id);
            if (!row.Replied && (state != "offline" && row.InProgress || !(row.Phase == 1 && state is "idle" or "offline"))) continue;
            var after = await AuditSnapshot(row.Project, ct);
            var before = JsonSerializer.Deserialize<string[]>(row.Before)!;
            var added = after?.Except(before, StringComparer.Ordinal).Take(5).ToArray() ?? [];
            Atomic(() =>
            {
                if (Exec("UPDATE fed_incoming SET audit_done=2 WHERE local=$p0 AND audit_done<2", row.Id) != 1) return;
                bool unavailable = after == null || after.Contains("<audit-unavailable>") || before.Contains("<audit-unavailable>");
                if (!unavailable && added.Length == 0) return;
                Mail(row.Topic, "audit", row.Target, "peer-mailbox", "只读任务变更核对", unavailable ? "无法核实 Git 状态，请检查工作区" : string.Join(" · ", added));
                published = true;
            });
        }
        return published;
    }

    internal InboxItem? SendFederated(string callerGrant, string address, string body, string[] files, string? document, string? hint, bool supersede, string? replyTo, bool? finalReply, string? replyPolicy)
    {
        var caller = Caller(callerGrant);
        string name = address.TrimStart('@');
        bool replying = name.StartsWith("reply-", StringComparison.Ordinal) && Guid.TryParseExact(name[6..], "N", out _);
        if (!replying)
        {
            var contact = ReturnContacts(caller.Id).FirstOrDefault(c=>c.Id==name);
            if (contact != null)
            {
                RequireExternalLeader(caller);
                if (replyTo == null) return SendContactNotice(callerGrant,caller,contact,body,document,files,hint,replyPolicy);
                var original = ReceivedTaskFor(caller.Id,replyTo);
                if (!Read("""
                    SELECT 1 FROM fed_incoming f JOIN fed_return_contact c ON c.grant_id=f.grant_id AND c.key=f.contact_key
                    WHERE f.local=$p0 AND c.id=$p1
                    """,r=>true,original.Id,contact.Id).Any()) throw new WorkbenchError("该联系人不是原任务发件人",WorkbenchFailure.Forbidden);
                name = "reply-"+original.Id;
                replying = true;
            }
        }
        if (DedicatedReader(caller.Id) && (!replying || CurrentPeerRequest(caller.Id) != name[6..]))
            throw new WorkbenchError("专用审阅会话仅可向当前外部来信地址回信", WorkbenchFailure.Forbidden);
        var remote = replying ? null : RemoteAddress(caller, address);
        if (!replying && remote == null) return null;
        RequireExternalLeader(caller);
        if (replyTo!=null && (!replying || ReceivedTaskFor(caller.Id,replyTo).Id!=name[6..]))
            throw new WorkbenchError("回信目标必须对应原外部任务",WorkbenchFailure.Forbidden);
        if (files.Length != 0) throw new WorkbenchError("跨端收件支持一份 Markdown，请通过 document 传入");
        string id = Guid.NewGuid().ToString("N");
        string? filename = null;
        byte[]? bytes = null;
        if (document != null)
        {
            string path = HandoffRepository.ProjectMarkdown(caller.Project, Topic(caller.TopicId).Folder, document);
            filename = Path.GetFileName(path);
            bytes = PeerFileRepository.ReadPeerBytes(path);
        }
        else if (Encoding.UTF8.GetByteCount(body) > 2048)
        {
            bytes = Encoding.UTF8.GetBytes(body); filename = "handoff.md"; body = body[..Math.Min(body.Length, 220)] + "…";
        }
        if (hint != null) body += "\n" + hint;
        if (replying)
        {
            var route = Read("""
                SELECT f.grant_id,f.request FROM fed_incoming f JOIN inbox i ON i.id=f.local
                WHERE f.local=$p0 AND i.target=$p1
                """, r => (r.GetString(0), r.GetString(1)), name[6..], caller.Id).SingleOrDefault();
            if (route.Item1 == null) throw new WorkbenchError("当前 Agent 无此回信地址", WorkbenchFailure.Forbidden);
            var g = Grant(route.Item1);
            void Check()
            {
                RequireExternalLeader(Caller(callerGrant));
                var current = Grant(g.Id);
                if (DedicatedReader(caller.Id) && CurrentPeerRequest(caller.Id) != name[6..])
                    throw new FederationException(403, "request_finished");
                if (current.Status != "approved" || current.Paused || (bytes != null && !current.AllowUpload))
                    throw new FederationException(403, "reply_disabled");
            }
            string? upload = bytes == null ? null : SavePeerFile(g.Id, g.NodeId, id, filename!, bytes, Check).UploadId;
            Atomic(() =>
            {
                Check();
                RecordPeerReply(g.Id, new(id, body, route.Item2, upload, FinalReply:replyTo==null ? null : finalReply??true)
                { ReplyPolicy = replyPolicy });
            });
            return new(id, g.Id, caller.Name, body, [], null, hint, "queued");
        }
        if (remote == null) throw new WorkbenchError("找不到远程 Agent");
        Atomic(() =>
        {
            var current = Caller(callerGrant);
            RequireExternalLeader(current);
            if (!RemoteRecipients(caller.TopicId,caller.Id).Any(r => r.Id == remote.Id)) throw new WorkbenchError("外部授权已失效");
            if (supersede) SupersedePeer(caller.Id, remote.Id);
            Exec("INSERT INTO fed_outbox(id,remote,window_id,body,name,content,expects_reply,reply_policy) VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7)",
                id, remote.Id, caller.Id, body, filename, bytes,(replyPolicy ?? (hint!=null?"result_only":"none"))!="none",replyPolicy);
            Mail(caller.TopicId, "outgoing", caller.Id, remote.Id, remote.AgentName + " · " + remote.NodeName, body,taskId:id);
        });
        return new(id, remote.Id, caller.Name, body, [], null, hint, "queued");
    }

    private InboxItem QueueFederatedChat(AgentWindow caller, RemoteCapsule remote, string body, string? document,
        string? hint, string post, bool supersede, string? replyPolicy) =>
        Atomic(() => new PeerDeliveryRepository(Db).QueueFederatedChat(caller, remote, body, document, hint, post, supersede, replyPolicy));

    internal List<PeerDispatch> Dispatches() =>
        ReadSnapshot(() => new PeerDeliveryRepository(Db).Dispatches());

    internal bool ClaimDispatch(string id) =>
        Atomic(() => new PeerDeliveryRepository(Db).ClaimDispatch(id));

    private void SupersedePeer(string source, string remote) =>
        Atomic(() => new PeerDeliveryRepository(Db).SupersedePeer(source, remote));

    private RemoteCapsule? RemoteAddress(AgentWindow caller, string address) =>
        ReadSnapshot(() => new PeerDeliveryRepository(Db).RemoteAddress(caller, address));

    internal InboxItem? ResendPeer(string grant, string original, string? address, bool supersede) =>
        Atomic(() => new PeerDeliveryRepository(Db).ResendPeer(grant, original, address, supersede));

    internal void FinishDispatch(PeerDispatch d, string status) =>
        Atomic(() => new PeerDeliveryRepository(Db).FinishDispatch(d, status));
}
