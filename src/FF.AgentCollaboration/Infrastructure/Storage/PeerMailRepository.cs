using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class PeerMailRepository(StoreSession db)
{
    internal void Mail(string topic, string kind, string source, string target, string label, string text, string? upload = null, string? taskId=null, string? replyTo=null)
    {
        db.Exec("INSERT INTO fed_mail(topic,kind,source,target,label,body,task_id,reply_to) VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7)",
            topic, kind, source, target, label, text, taskId, replyTo);
        if (upload != null) db.Exec("INSERT INTO fed_mail_file VALUES(last_insert_rowid(),$p0)", upload);
    }

    internal byte[] MailDocument(long seq)
    {
        var relative = db.Read("SELECT f.relative FROM fed_mail_file m JOIN fed_file f ON f.id=m.file_id WHERE m.seq=$p0", r => r.GetString(0), seq)
            .SingleOrDefault() ?? throw new FederationException(404, "file_expired");
        return PeerFileRepository.ReadPeerBytes(new PeerFileRepository(db).PeerPath(relative));
    }

    internal string MailBody(long seq) => db.Read("SELECT body FROM fed_mail WHERE seq=$p0", row=>row.GetString(0), seq)
        .SingleOrDefault() ?? throw new WorkbenchError("消息不存在", WorkbenchFailure.NotFound);

    internal List<PeerMail> RecentPeerMail(string? topic = null, long[]? sequences = null) => db.Read("""
        WITH recent AS MATERIALIZED (
            SELECT * FROM fed_mail WHERE ($p0 IS NULL OR topic=$p0)
            AND ($p1 IS NULL OR seq IN (SELECT value FROM json_each($p1))) ORDER BY seq DESC LIMIT 100
        ), receipts AS MATERIALIZED (
            SELECT m.*, i.work_state, i.acknowledged, i.state AS local_delivery, o.state AS dispatch,
                   (SELECT substr(e.body,6) FROM fed_received e WHERE e.remote=m.target AND e.request_id=m.task_id
                    AND e.kind='receipt' AND e.body IN ('work:queued','work:working','work:replying','work:need_info','work:completed','work:replied')
                    ORDER BY e.seq DESC LIMIT 1) AS remote_work,
                   (SELECT substr(e.body,10) FROM fed_received e WHERE e.remote=m.target AND e.request_id=m.task_id
                    AND e.kind='receipt' AND e.body IN ('delivery:pending','delivery:writing','delivery:delivered','delivery:delivery_uncertain','delivery:ignored')
                    ORDER BY e.seq DESC LIMIT 1) AS remote_delivery
            FROM recent m LEFT JOIN inbox i ON m.kind IN ('incoming','reply-in','permission') AND i.id=m.task_id
            LEFT JOIN fed_outbox o ON m.kind='outgoing' AND o.remote=m.target AND o.id=m.task_id
        )
        SELECT seq,topic,kind,source,target,label,substr(body,1,200),strftime('%Y-%m-%dT%H:%M:%SZ',created),
               EXISTS(SELECT 1 FROM fed_mail_file l JOIN fed_file f ON f.id=l.file_id WHERE l.seq=m.seq),
               CASE WHEN acknowledged=0 THEN
                    CASE WHEN local_delivery='delivered' AND work_state='queued' THEN 'received' ELSE work_state END
                    WHEN kind='outgoing' AND remote_delivery IS NOT 'ignored' AND (dispatch IS NULL OR dispatch IN ('accepted','pending','sending'))
                    THEN CASE WHEN remote_delivery='delivered' AND (remote_work IS NULL OR remote_work='queued') THEN 'received'
                              ELSE coalesce(remote_work,CASE WHEN dispatch IN ('pending','sending') THEN 'queued' END) END END,
               CASE WHEN acknowledged=1 THEN 'ignored' WHEN local_delivery IS NOT NULL THEN local_delivery
                    WHEN kind='outgoing' AND task_id IS NOT NULL THEN coalesce(remote_delivery,dispatch,'accepted')
                    WHEN kind='reply-in' THEN 'accepted' WHEN kind='reply-out' THEN 'sent'
                    WHEN kind='blocked' THEN 'blocked' END,
               CASE WHEN kind='incoming' THEN (SELECT count(*) FROM fed_attachment a JOIN fed_file f ON f.id=a.file WHERE a.local=m.task_id) ELSE 0 END
        FROM receipts m ORDER BY seq DESC
        """, r => new PeerMail(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
            r.GetString(6), r.GetString(7), r.GetBoolean(8), Optional(r,9), Optional(r,10), r.GetInt32(11)),topic,
            sequences == null ? null : JsonSerializer.Serialize(sequences));

    internal string? CurrentPeerRequest(string window) => db.Read("""
        SELECT f.local FROM inbox i JOIN fed_incoming f ON f.local=i.id JOIN fed_grant g ON g.id=f.grant_id
        WHERE i.target=$p0 AND i.acknowledged=0 AND f.active>0 AND g.status='approved' AND g.paused=0
        """, r => r.GetString(0), window).SingleOrDefault();

    internal string ReadCurrentPeerDocument(string grant, string address)
    {
        string? id = CurrentPeerRequest(new WindowRepository(db).Caller(grant).Id);
        if (id != null && new InboxRepository(db).Preview(id).Document is string file && (address == id || address == id[..8] || string.Equals(address, file, StringComparison.OrdinalIgnoreCase)))
            return Encoding.UTF8.GetString(PeerFileRepository.ReadPeerBytes(file));
        throw new WorkbenchError("仅可读取当前外部任务的交接文档", WorkbenchFailure.Forbidden);
    }

    internal void UploadBlocked(string owner, string reason)
    {
        var grant = new PeerAccessRepository(db).Grant(owner);
        Mail(new WindowRepository(db).Window(grant.WindowId).TopicId, "blocked", "peer-mailbox", grant.WindowId, grant.NodeName, reason);
    }

    internal void QueueIncoming(string id, AgentWindow w, string source, string label, string body, string? path, string? hint, string? policy = null)
    {
        if (new TopicRepository(db).Topic(w.TopicId).Status != "active") throw new FederationException(409, "topic_closed");
        db.Exec("""
            INSERT INTO inbox(id,source,target,sender,text,files,document,return_hint,state,document_ref,topic_id,created_at,wake_requested,reply_policy)
            VALUES($p0,$p1,$p2,$p3,$p4,'[]',$p5,$p6,'pending',$p7,$p8,CURRENT_TIMESTAMP,$p9,$p10)
            """, id, source, w.Id, label, body, path != null, hint, path, w.TopicId, w.AutoReceive, policy);
    }

    internal void QueuePeerRequest(PeerGrant grant, PeerMessage input, string body)
    {
        var window = new WindowRepository(db).Window(grant.WindowId);
        string id = Guid.NewGuid().ToString("N");
        string? path = input.UploadId == null ? null : new PeerFileRepository(db).BindPeerFile(grant.Id, input.UploadId, id);
        string label = grant.NodeName + "#" + grant.NodeId[..8];
        string header = grant.PermissionMode == "read_only"
            ? "[EXTERNAL_COLLAB_POLICY: READ_ONLY | DO NOT EDIT/WRITE/COMMIT/PUSH ANY FILES] " : "[EXTERNAL_COLLAB_POLICY: READ_WRITE] ";
        string? contactKey = input.ContactKey == null ? null : WorkbenchInput.Id(input.ContactKey);
        if (contactKey != null) header += "[RETURN_CONTACT: " + ScopedContactId(grant.Id,contactKey) + "] ";
        db.Exec("INSERT INTO fed_incoming(local,grant_id,request,upload,contact_key) VALUES($p0,$p1,$p2,$p3,$p4)", id, grant.Id, input.Id, input.UploadId, contactKey);
        string reply = "用 FF.AgentCollaboration agent send-to-agent --target @reply-" + id + " 回信，--replyTo 填本条 MSG_ID，可附 Markdown 文档。";
        QueueIncoming(id, window, "peer-mailbox", label,
            header + body + (input.ExpectsReply ? "" : "\nGROUP_REPLY: 如需答复，请" + reply),
            path, input.ExpectsReply ? "请" + reply : null, InboxItem.ValidateReplyPolicy(input.ReplyPolicy));
        var files = new PeerAttachmentRepository(db).BindAttachments(grant, input.Id, input.Id, id, input.AttachmentIds ?? []);
        if (files.Length > 0) db.Exec("UPDATE inbox SET files=$p1 WHERE id=$p0", id, JsonSerializer.Serialize(files));
        db.Exec("UPDATE inbox SET work_state='queued' WHERE id=$p0",id);
        Mail(window.TopicId, "incoming", "peer-mailbox", window.Id, label, body, input.UploadId,id);
    }

    internal void WithdrawPeerInbox(string grant)
    {
        db.Exec("UPDATE fed_incoming SET active=0 WHERE grant_id=$p0", grant);
        db.Exec("""
        UPDATE inbox SET acknowledged=1,wake_requested=0 WHERE state='pending' AND id IN(SELECT local FROM fed_incoming WHERE grant_id=$p0)
        """, grant);
    }

    // 来信和联系人列表可能先后到达，用同一授权和绑定计算稳定的收件地址。
    internal static string ScopedContactId(string scope, string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(scope + ":" + key)).AsSpan(0, 16));
}
