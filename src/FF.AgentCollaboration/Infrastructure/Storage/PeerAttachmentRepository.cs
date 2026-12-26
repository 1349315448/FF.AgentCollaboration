using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class PeerAttachmentRepository(StoreSession db)
{
    internal List<PeerAttachmentApproval> AttachmentApprovals() => db.Read("""
        SELECT o.id,w.id,w.name,r.agent||' · '||r.name,
            (SELECT json_group_array(name) FROM fed_send_file f WHERE f.dispatch=o.id),o.attach_to
        FROM fed_outbox o JOIN fed_remote r ON r.id=o.remote JOIN windows w ON w.id=o.window_id AND w.closed=0
        WHERE o.state='awaiting_user' ORDER BY o.rowid
        """, r => new PeerAttachmentApproval(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
        JsonSerializer.Deserialize<string[]>(r.GetString(4))!, Optional(r,5)));

    internal bool AttachmentPermission(string window) =>
        db.Read("SELECT 1 FROM fed_attachment_right WHERE window=$p0", _ => true, window).Any();

    internal void RevokeAttachmentPermission(string window) =>
        db.Exec("DELETE FROM fed_attachment_right WHERE window=$p0", new WindowRepository(db).Window(WorkbenchInput.Id(window)).Id);

    internal void DecideAttachment(string request, string action)
    {
        string id = WorkbenchInput.Id(request);
        var item = AttachmentApprovals().FirstOrDefault(entry => entry.Id == id)
            ?? throw new WorkbenchError("附件请求已处理", WorkbenchFailure.Conflict);
        if (action == "reject")
        {
            db.Exec("UPDATE fed_outbox SET state='rejected' WHERE id=$p0", id);
            db.Exec("DELETE FROM fed_send_file WHERE dispatch=$p0", id);
            return;
        }
        if (action is not ("once" or "always")) throw new WorkbenchError("请选择授权方式");
        if (action == "always") db.Exec("INSERT OR IGNORE INTO fed_attachment_right VALUES($p0)", item.AgentId);
        db.Exec("UPDATE fed_outbox SET state='pending' WHERE id=$p0", id);
    }

    internal List<OutgoingAttachment> OutgoingAttachments(string dispatch) =>
        db.Read("SELECT id,name,CASE WHEN disk_size IS NULL THEN content END,temporary FROM fed_send_file WHERE dispatch=$p0 ORDER BY rowid",
            r => new OutgoingAttachment(r.GetString(0),r.GetString(1),r.IsDBNull(2)?null:(byte[])r[2],r.GetBoolean(3)), dispatch);

    internal string[] BindAttachments(PeerGrant grant, string dispatch, string original, string local, string[] ids)
    {
        if (ids.Length == 0) return [];
        if (!grant.AllowUpload) throw new FederationException(403, "upload_disabled");
        return ids.Select(file =>
        {
            string path = new PeerFileRepository(db).BindPeerFile(grant.Id, file, dispatch);
            db.Exec("INSERT OR IGNORE INTO fed_attachment VALUES($p0,$p1,$p2,$p3)", dispatch, file, original, local);
            return path;
        }).ToArray();
    }

    internal object ReceiveSupplement(PeerGrant grant, PeerMessage input, string? sender)
    {
        string original = WorkbenchInput.Id(input.AttachTo);
        if (input.Id == original) throw new FederationException(409, "file_parent_conflict");
        string local = db.Read("""
            SELECT i.local FROM fed_incoming i JOIN fed_request r ON r.id=i.request AND r.grant_id=i.grant_id
            WHERE i.grant_id=$p0 AND i.request=$p1 AND r.sender IS $p2
            """, r => r.GetString(0), grant.Id, original, sender).SingleOrDefault() ??
            throw new FederationException(403, "file_parent_unavailable");
        var prior = db.Read("SELECT local,file FROM fed_attachment WHERE dispatch=$p0 AND original=$p1 ORDER BY file",
            r => (r.GetString(0), r.GetString(1)), input.Id, original);
        if (prior.Count != 0)
        {
            if (prior.Any(item => item.Item1 != local) ||
                !prior.Select(item => item.Item2).SequenceEqual(input.AttachmentIds!.Order(StringComparer.Ordinal)))
                throw new FederationException(409, "attachment_id_conflict");
            return new { input.Id, status = "accepted", permissionMode = grant.PermissionMode };
        }
        var paths = BindAttachments(grant, input.Id, original, local, input.AttachmentIds!);
        var existing = new InboxRepository(db).Preview(local).Files;
        db.Exec("UPDATE inbox SET files=$p1 WHERE id=$p0", local,
            JsonSerializer.Serialize(existing.Concat(paths).Distinct(StringComparer.OrdinalIgnoreCase)));
        return new { input.Id, status = "accepted", permissionMode = grant.PermissionMode };
    }

    internal object MailAttachments(long seq) => db.Read("""
        SELECT f.id,f.name,f.size FROM fed_mail m JOIN fed_attachment a ON a.local=m.task_id JOIN fed_file f ON f.id=a.file
        WHERE m.seq=$p0 AND m.kind='incoming' ORDER BY a.rowid
        """, r => new { id=r.GetString(0), name=r.GetString(1), bytes=r.GetInt64(2) }, seq);

    internal (string Name,Stream Content) MailAttachment(long seq, string id)
    {
        var found = db.Read("""
            SELECT f.name,f.relative FROM fed_mail m JOIN fed_attachment a ON a.local=m.task_id JOIN fed_file f ON f.id=a.file
            WHERE m.seq=$p0 AND m.kind='incoming' AND f.id=$p1 AND (f.expires_at IS NULL OR f.expires_at>unixepoch())
            """, r => (r.GetString(0), r.GetString(1)), seq, WorkbenchInput.Id(id)).SingleOrDefault();
        if (found.Item1 == null) throw new FederationException(404, "file_expired");
        var path = new PeerFileRepository(db).PeerPath(found.Item2);
        return (found.Item1,ProjectFileBrowser.OpenVerified(path));
    }
}
