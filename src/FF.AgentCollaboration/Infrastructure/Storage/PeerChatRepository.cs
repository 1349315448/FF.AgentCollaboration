using FF.AgentCollaboration.Domain;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class PeerChatRepository(StoreSession db)
{
    internal void QueueHumanChat(string post,WorkbenchTopic topic,string peer,string body)
    {
        var leader = new ChatRouteRepository(db).ExternalLeader(topic.Id);
        if (new PeerAccessRepository(db).DedicatedReader(leader.Id)) throw new WorkbenchError("请使用可正常协作的当前组长",WorkbenchFailure.Forbidden);
        string[] parts = peer.Split(':',3);
        if (parts.Length < 2) throw new WorkbenchError("请选择已授权的跨端用户");
        string id = WorkbenchInput.Id(parts[1]);
        string delivery = Guid.NewGuid().ToString("N");
        string label;
        if (parts[0] == "remote" && parts.Length == 2)
        {
            var remote = new RemoteDirectoryRepository(db).RemoteRecipients(topic.Id,leader.Id).SingleOrDefault(r => r.Id == id)
                ?? throw new WorkbenchError("没有对端用户的有效协作授权",WorkbenchFailure.Forbidden);
            label = remote.NodeName + " · 用户";
            db.Exec("INSERT INTO fed_chat_outbox(id,remote,leader,body,direction) VALUES($p0,$p1,$p2,$p3,'request')",
                delivery,id,leader.Id,body);
        }
        else if (parts[0] == "grant")
        {
            var grant = new PeerAccessRepository(db).Grant(id);
            if (grant.WindowId != leader.Id || grant.Status != "approved" || grant.Paused)
                throw new WorkbenchError("没有对端用户的有效协作授权",WorkbenchFailure.Forbidden);
            string? contact = parts.Length == 3 ? WorkbenchInput.Id(parts[2]) : null;
            var address = db.Read("""
                SELECT key,name FROM fed_return_contact WHERE grant_id=$p0 AND ($p1 IS NULL OR id=$p1)
                ORDER BY id LIMIT 2
                """,r=>(Key:r.GetString(0),Name:r.GetString(1)),id,contact);
            if (contact != null && address.Count != 1 || address.Count > 1)
                throw new WorkbenchError("请选择有明确回信小组的对端用户",WorkbenchFailure.Conflict);
            var target = address.SingleOrDefault();
            label = grant.NodeName + " · 用户";
            if (target.Name != null) label += " · " + target.Name;
            db.Exec("INSERT INTO fed_chat_outbox(id,remote,leader,body,direction,chat_to) VALUES($p0,$p1,$p2,$p3,'event',$p4)",
                delivery,id,leader.Id,body,target.Key);
            db.Exec("INSERT INTO fed_event(grant_id,id,kind,request_id,body) VALUES($p0,$p1,'human-chat',$p1,$p2)",
                id,delivery,body);
        }
        else throw new WorkbenchError("请选择已授权的跨端用户");
        new ChatPostRepository(db).LinkChat(delivery,post,topic.Id,id,label,true);
    }

    internal object AcceptHumanChat(string token,string node,PeerHumanChat message)
    {
        string id = WorkbenchInput.Id(message.Id);
        string body = WorkbenchInput.Text(message.Text,"消息",8000);
        var grant = new PeerAccessRepository(db).Grant(new PeerAccessRepository(db).AuthorizePeer(token,node));
        var leader = new WindowRepository(db).Window(grant.WindowId);
        new ChatRouteRepository(db).RequireExternalLeader(leader);
        if (grant.Paused) throw new FederationException(403,"peer_paused");
        var prior = db.Read("SELECT body FROM fed_chat_received WHERE grant_id=$p0 AND id=$p1", r=>r.GetString(0),grant.Id,id).SingleOrDefault();
        if (prior != null)
        {
            if (prior != body) throw new FederationException(409,"message_id_conflict");
            return new { id,state = "delivered" };
        }
        db.Exec("INSERT INTO fed_chat_received(grant_id,id,body) VALUES($p0,$p1,$p2)",grant.Id,id,body);
        new PeerMailRepository(db).Mail(leader.TopicId,"human-in",grant.Id,InboxItem.ChatUser,grant.NodeName + " · 用户",body,taskId:id);
        return new { id,state = "delivered" };
    }

    internal void ReceiveHumanChat(string remote,PeerEvent item)
    {
        string id = WorkbenchInput.Id(item.RequestId);
        string body = WorkbenchInput.Text(item.Text,"消息",8000);
        string? topicId = item.ChatTo == null ? null : db.Read("""
            SELECT b.topic FROM fed_contact_binding b JOIN topics t ON t.id=b.topic AND t.leader_window_id=b.agent
            WHERE b.remote=$p0 AND b.key=$p1
            """,r=>r.GetString(0),remote,WorkbenchInput.Id(item.ChatTo)).SingleOrDefault();
        var candidates = new RemoteDirectoryRepository(db).RemoteCapsules().Where(r => r.Id == remote && r.Status == "approved")
            .Where(r => item.ChatTo == null || r.TopicId == topicId)
            .Where(r => new TopicRepository(db).Topic(r.TopicId) is { Status:"active", LeaderWindowId: string leader } && !r.DeniedAgentIds.Contains(leader))
            .Take(2).ToArray();
        var capsule = candidates.Length == 1 ? candidates[0] : null;
        if (capsule != null)
            new PeerMailRepository(db).Mail(capsule.TopicId,"human-in",remote,InboxItem.ChatUser,capsule.NodeName + " · 用户",body,taskId:id);
        db.Exec("INSERT OR IGNORE INTO fed_chat_outbox(id,remote,leader,body,direction) VALUES($p0,$p1,'',$p2,'receipt')",
            id,remote,capsule == null ? "no_group" : "delivered");
    }

    internal void ConfirmHumanChat(string token,string node,string delivery,bool delivered)
    {
        string grant = new PeerAccessRepository(db).AuthorizePeer(token,node);
        db.Exec("UPDATE fed_chat_outbox SET state=$p2 WHERE id=$p0 AND remote=$p1 AND direction='event' AND state='pending'",
            WorkbenchInput.Id(delivery),grant,delivered ? "delivered" : "no_group");
    }

    internal HumanChatDispatch[] HumanChatDispatches() => db.Read("""
        SELECT id,remote,body,direction FROM fed_chat_outbox
        WHERE direction IN ('request','receipt') AND state='pending' AND next_try<=unixepoch()
        ORDER BY rowid LIMIT 8
        """,r=>new HumanChatDispatch(r.GetString(1),r.GetString(0),r.GetString(2),r.GetString(3)=="receipt")).ToArray();

    internal void VerifyHumanChatSender(HumanChatDispatch item)
    {
        // A route failure receipt updates only the matching human message on the already authenticated connection.
        if (item.Receipt) return;
        string leader = db.Read("SELECT leader FROM fed_chat_outbox WHERE id=$p0",r=>r.GetString(0),item.Id).Single();
        var window = new WindowRepository(db).Window(leader);
        new ChatRouteRepository(db).RequireExternalLeader(window);
        if (!new RemoteDirectoryRepository(db).RemoteRecipients(window.TopicId,leader).Any(r => r.Id == item.Remote))
            throw new WorkbenchError("对端授权已失效",WorkbenchFailure.Forbidden);
    }

    internal void FinishHumanChat(string id,string state)
    {
        if (state == "retry") db.Exec("UPDATE fed_chat_outbox SET next_try=unixepoch()+15 WHERE id=$p0",id);
        else db.Exec("UPDATE fed_chat_outbox SET state=$p1 WHERE id=$p0",id,state);
    }
}
