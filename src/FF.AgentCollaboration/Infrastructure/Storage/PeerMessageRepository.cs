using System.Security.Cryptography;
using FF.AgentCollaboration.Domain;
using Microsoft.Data.Sqlite;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class PeerMessageRepository(StoreSession db)
{
    internal void ChargePeerQuota(PeerGrant grant,string name)
    {
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (grant.CommandAuthorized)
        {
            db.Exec("UPDATE fed_grant SET last_received=$p1,name=$p2 WHERE id=$p0",grant.Id,now,name);
            return;
        }
        db.Exec("""
            UPDATE fed_grant SET total=total+1,hourly=CASE WHEN hour=$p1 THEN hourly+1 ELSE 1 END,hour=$p1,
            daily=CASE WHEN day=$p2 THEN daily+1 ELSE 1 END,day=$p2,last_received=$p3,name=$p4 WHERE id=$p0
            """,grant.Id,FederationPolicy.Period("hourly",now).Start,FederationPolicy.Period("daily",now).Start,now,name);
    }

    internal void RecordPeerReply(string grant, PeerMessage input)
    {
        string id = WorkbenchInput.Id(input.Id), source = WorkbenchInput.Id(input.RequestId);
        string body = WorkbenchInput.Text(input.Text, "回信", 8000);
        var g = new PeerAccessRepository(db).Grant(grant);
        if (g.Status != "approved" || g.Paused) throw new FederationException(403, "invalid_grant");
        var window = new WindowRepository(db).Window(g.WindowId);
        if (!db.Read("SELECT 1 FROM fed_request WHERE grant_id=$p0 AND id=$p1", r => true, grant, source).Any())
            throw new FederationException(404, "unknown_request");
        string? policy = InboxItem.ValidateReplyPolicy(input.ReplyPolicy);
        if (db.Exec("INSERT OR IGNORE INTO fed_event(grant_id,id,kind,request_id,body,final_reply,reply_policy) VALUES($p0,$p1,'reply',$p2,$p3,$p4,$p5)",
            grant, id, source, body, input.FinalReply, policy) == 0)
        {
            if (!db.Read("SELECT 1 FROM fed_event WHERE grant_id=$p0 AND id=$p1 AND kind='reply' AND request_id=$p2 AND body=$p3 AND final_reply IS $p4 AND reply_policy IS $p5",
                r => true, grant, id, source, body, input.FinalReply, policy).Any() ||
                db.Read("SELECT file_id FROM fed_reply_doc WHERE grant_id=$p0 AND event_id=$p1", r => r.GetString(0), grant, id).SingleOrDefault() != input.UploadId)
                throw new FederationException(409, "reply_id_conflict");
            return;
        }
        if (input.UploadId != null)
        {
            if (!g.AllowUpload) throw new FederationException(403, "upload_disabled");
            new PeerFileRepository(db).BindPeerFile(grant, input.UploadId, id);
            db.Exec("INSERT INTO fed_reply_doc VALUES($p0,$p1,$p2)", grant, id, input.UploadId);
        }
        new PeerMailRepository(db).Mail(window.TopicId, "reply-out", window.Id, "peer-mailbox", g.NodeName, body);
        if (input.FinalReply is bool final)
        {
            var task=db.Read("""
                SELECT i.id,i.source,i.work_state,i.return_hint IS NOT NULL FROM inbox i JOIN fed_incoming f ON f.local=i.id
                WHERE f.grant_id=$p0 AND f.request=$p1 AND i.acknowledged=0
                """,r=>new TaskReceiptRepository.ReceivedTask(r.GetString(0),r.GetString(1),Optional(r,2),r.GetBoolean(3)),grant,source).SingleOrDefault();
            if (task!=null) new TaskReceiptRepository(db).RecordTaskReply(task,final);
        }
        if (input.FinalReply!=false)
            db.Exec("UPDATE fed_incoming SET active=0 WHERE grant_id=$p0 AND request=$p1", grant, source);
    }
}
