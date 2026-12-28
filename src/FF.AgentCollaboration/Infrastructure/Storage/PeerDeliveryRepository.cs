using System.Text.Json;
using System.Text;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class PeerDeliveryRepository(StoreSession db)
{
    internal InboxItem QueueFederatedChat(AgentWindow caller, RemoteCapsule remote, string body, string? document,
        string? hint, string post, bool supersede, string? replyPolicy)
    {
        new ChatRouteRepository(db).RequireExternalLeader(caller);
        string id = Guid.NewGuid().ToString("N");
        string? name = document == null ? null : Path.GetFileName(document);
        byte[]? bytes = document == null ? null : PeerFileRepository.ReadPeerBytes(document);
        if (bytes == null && Encoding.UTF8.GetByteCount(body) > 2048)
        {
            bytes = Encoding.UTF8.GetBytes(body);
            name = "handoff.md";
            body = body[..Math.Min(body.Length,220)] + "…";
        }
        if (hint != null) body += "\n" + hint;
        if (supersede) SupersedePeer(caller.Id, remote.Id);
        db.Exec("INSERT INTO fed_outbox(id,remote,window_id,body,name,content,expects_reply,reply_policy) VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7)",
            id,remote.Id,caller.Id,body,name,bytes,(replyPolicy ?? (hint!=null?"result_only":"none"))!="none",replyPolicy);
        new PeerMailRepository(db).Mail(caller.TopicId,"outgoing",caller.Id,remote.Id,remote.AgentName,body,taskId:id);
        new ChatPostRepository(db).LinkChat(id,post,caller.TopicId,remote.Id,remote.AgentName,true);
        return new(id,remote.Id,caller.Name,body,[],document,hint,"queued");
    }

    internal List<PeerDispatch> Dispatches() => db.Read("""
        SELECT id,remote,window_id,body,name,content,expects_reply,attach_to,reply_policy FROM fed_outbox WHERE state='pending' AND next_try<=unixepoch() ORDER BY rowid LIMIT 8
        """, r => new PeerDispatch(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), Optional(r, 4),
            r.IsDBNull(5) ? null : (byte[])r[5],r.GetBoolean(6),Optional(r,7),Optional(r,8)));

    // 0 尚未发出，1 首次发送中，2 存在可能被对端接受的尝试。后续限流不能撤销此前的未知结果。
    internal bool ClaimDispatch(string id) => db.Exec("UPDATE fed_outbox SET state='sending',started=CASE WHEN started=0 THEN 1 ELSE 2 END WHERE id=$p0 AND state='pending'", id) == 1;

    internal void SupersedePeer(string source, string remote) =>
        db.Exec("UPDATE fed_outbox SET state='superseded' WHERE window_id=$p0 AND remote=$p1 AND state='pending' AND started=0", source, remote);

    internal RemoteCapsule? RemoteAddress(AgentWindow caller, string address)
    {
        string name = address.TrimStart('@');
        var remote=new RemoteDirectoryRepository(db).RemoteCapsules().SingleOrDefault(r=>r.Id==name && r.TopicId==caller.TopicId && r.Status=="approved");
        if (remote?.DeniedAgentIds.Contains(caller.Id)==true)
            throw new WorkbenchError("当前 Agent 无权限向此好友请求协作",WorkbenchFailure.Forbidden);
        return remote;
    }

    internal string? CancelPeer(string grant, string? id, string? address)
    {
        var caller = new WindowRepository(db).Caller(grant);
        if (address != null)
        {
            var remote = RemoteAddress(caller, address);
            if (remote == null) return null;
            id = db.Read("SELECT id FROM fed_outbox WHERE window_id=$p0 AND remote=$p1 AND state='pending' AND started=0 ORDER BY rowid DESC LIMIT 1",
                r => r.GetString(0), caller.Id, remote.Id).SingleOrDefault() ?? throw new WorkbenchError("没有尚未发送的外部消息", WorkbenchFailure.Conflict);
        }
        if (!db.Read("SELECT 1 FROM fed_outbox WHERE window_id=$p0 AND id=$p1", r => true, caller.Id, id).Any()) return null;
        if (db.Exec("UPDATE fed_outbox SET state='cancelled' WHERE window_id=$p0 AND id=$p1 AND state='pending' AND started=0", caller.Id, id) != 1)
            throw new WorkbenchError("消息已进入跨端发送流程，无法撤回", WorkbenchFailure.Conflict);
        return id;
    }

    internal InboxItem? ResendPeer(string grant, string original, string? address, bool supersede)
    {
        var caller = new WindowRepository(db).Caller(grant);
        var prior = db.Read("SELECT remote,body,name,content IS NOT NULL FROM fed_outbox WHERE id=$p0 AND window_id=$p1",
            r => (Remote: r.GetString(0), Body: r.GetString(1), Name: Optional(r, 2), Available: r.GetBoolean(3)), original, caller.Id).SingleOrDefault();
        if (prior.Remote == null) return null;
        new ChatRouteRepository(db).RequireExternalLeader(caller);
        CompliancePolicy.RequireNoPlaintextSecret(prior.Body, "message", "消息未重发");
        if (prior.Name != null && !prior.Available) throw new WorkbenchError("原附件已过期，请重新提供文档");
        if (string.Equals(prior.Name, "handoff.md", StringComparison.OrdinalIgnoreCase) && prior.Available)
        {
            byte[]? full = db.Read("SELECT content FROM fed_outbox WHERE id=$p0",
                r => r.IsDBNull(0) ? null : (byte[])r.GetValue(0), original).SingleOrDefault();
            if (full != null)
                CompliancePolicy.RequireNoPlaintextSecret(Encoding.UTF8.GetString(full), "message", "消息未重发");
        }
        var remote = RemoteAddress(caller, address ?? prior.Remote) ?? throw new WorkbenchError("请指定已批准的远程胶囊");
        string id = Guid.NewGuid().ToString("N");
        new WindowRepository(db).Caller(grant);
        if (supersede) SupersedePeer(caller.Id, remote.Id);
        db.Exec("INSERT INTO fed_outbox(id,remote,window_id,body,name,content,expects_reply,reply_policy) SELECT $p0,$p1,window_id,body,name,content,expects_reply,reply_policy FROM fed_outbox WHERE id=$p2", id, remote.Id, original);
        new PeerMailRepository(db).Mail(caller.TopicId, "outgoing", caller.Id, remote.Id, remote.AgentName, prior.Body,taskId:id);
        return new(id, remote.Id, caller.Name, prior.Body, [], null, null, "queued");
    }

    internal void FinishDispatch(PeerDispatch d, string status)
    {
        if (status is "retry" or "unaccepted")
        {
            db.Exec("UPDATE fed_outbox SET state='pending',next_try=unixepoch()+15,started=CASE WHEN $p1 AND started=1 THEN 0 ELSE 2 END WHERE id=$p0 AND state='sending'",
                d.Id, status == "unaccepted");
            return;
        }
        if (db.Exec("UPDATE fed_outbox SET state=$p1 WHERE id=$p0 AND state='sending'", d.Id, status) == 0) return;
        if (status != "accepted")
        {
            var topic = new ChatRouteRepository(db).UserDispatchOrigin(d.Remote,d.Id).Topic ??
                db.Read("SELECT topic_id FROM windows WHERE id=$p0", r => r.GetString(0), d.Window).FirstOrDefault();
            if (topic != null) new PeerMailRepository(db).Mail(topic, "blocked", d.Window, d.Remote, "外部投递被拦截", status);
        }
    }
}
