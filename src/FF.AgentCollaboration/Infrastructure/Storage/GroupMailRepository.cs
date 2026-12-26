using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class GroupMailRepository(StoreSession db)
{
    internal void RecheckGroupInbox(GroupRosterRepository.GroupLink link,PeerGrant grant)
    {
        var roster=new GroupRosterRepository(db).LocalGroupRoster(link,grant);
        if (!roster.Active || !link.Remote.Active || link.RemoteStatus!="approved")
        {
            new PeerMailRepository(db).WithdrawPeerInbox(link.Id);
            return;
        }
        db.Exec("""
            UPDATE inbox SET acknowledged=1,wake_requested=0 WHERE state='pending' AND id IN (
                SELECT m.inbox FROM fed_group_mail m WHERE m.link=$p0 AND m.incoming=1 AND
                (m.target NOT IN (SELECT value FROM json_each($p1))
                 OR (m.sender IS NOT NULL AND m.sender NOT IN (SELECT value FROM json_each($p2)))
                 OR (NOT $p3 AND json_array_length(m.packet,'$.files')>0))
            )
            """,link.Id,GroupRosterRepository.GroupEncode(roster.Members.Select(member=>member.Id)),GroupRosterRepository.GroupEncode(link.Remote.Members.Select(member=>member.Id)),
            grant.GroupAllowsUpload);
    }

    internal GroupReceipt ReceiveGroupMessage(GroupRosterRepository.GroupLink link,GroupPacket packet)
    {
        string id=WorkbenchInput.Id(packet.Id);
        var prior=db.Read("""
            SELECT link,packet FROM fed_group_mail WHERE id=$p0 AND incoming=1
            """,r=>(Link:r.GetString(0),Packet:r.GetString(1)),id).SingleOrDefault();
        string encoded=GroupRosterRepository.GroupEncode(packet);
        if (prior.Link!=null)
        {
            if (prior.Link!=link.Id || prior.Packet!=encoded) throw new FederationException(409,"message_id_conflict");
            return new GroupReceiptRepository(db).GroupReceipts(link.Id,[id]).Single();
        }
        var grant=new PeerAccessRepository(db).Grant(link.Id);
        if (new GroupReceiptRepository(db).GroupPacketDenial(link,grant,packet) is string denied) return new(id,denied,null);
        string text=WorkbenchInput.Text(packet.Text,"跨端消息",8000);
        string? quote=null;
        if (packet.ReplyTo!=null)
        {
            quote=db.Read("""
                SELECT post FROM fed_group_mail WHERE link=$p0 AND id=$p1 AND incoming=0
                AND sender IS $p2 AND target IS $p3
                """,r=>r.GetString(0),link.Id,WorkbenchInput.Id(packet.ReplyTo),packet.Recipient,packet.Sender).SingleOrDefault();
            if (quote==null) return new(id,"blocked",null);
        }
        long bytes=0;
        string[] paths=packet.Files.Select(file=>{
            var upload=db.Read("""
                SELECT f.name,f.size FROM fed_file f JOIN fed_group_upload p ON p.file=f.id
                WHERE f.owner=$p0 AND f.id=$p1 AND p.message=$p2 AND p.sender IS $p3 AND p.recipient IS $p4
                """,r=>(Name:r.GetString(0),Bytes:r.GetInt64(1)),link.Id,WorkbenchInput.Id(file.Id),
                id,packet.Sender,packet.Recipient).SingleOrDefault();
            if (upload.Name!=file.Name || (bytes+=upload.Bytes)>(packet.Files.All(part=>part.Temporary)?WorkbenchStore.TemporaryChatLimit:WorkbenchStore.ChatUploadLimit))
                throw new FederationException(409,"invalid_upload");
            return new PeerFileRepository(db).BindPeerFile(link.Id,file.Id,id);
        }).ToArray();
        string? inbox=packet.Recipient!=null?Guid.NewGuid().ToString("N"):null;
        var from=GroupRosterRepository.GroupMemberTarget(link,packet.Sender);
        var topic=new TopicRepository(db).Topic(link.Topic);
        new ChatPostRepository(db).SaveChat(id,new(from.Key,from.Name+" · "+link.Remote.Name+" · "+link.User,topic.Id,topic.Project),text,[],quote);
        if (inbox!=null)
        {
            var window=new WindowRepository(db).Window(packet.Recipient!);
            string readMode=grant.PermissionMode=="read_only"
                ? "[EXTERNAL_COLLAB_POLICY: READ_ONLY | DO NOT EDIT/WRITE/COMMIT/PUSH ANY FILES] "
                : "[EXTERNAL_COLLAB_POLICY: READ_WRITE] ";
            string reply="请用 FF.AgentCollaboration agent send-to-agent --target @reply-"+inbox+" 回信，--replyTo 填本条 MSG_ID。";
            db.Exec("""
                INSERT INTO fed_request(grant_id,id,body,permission,expects_reply,sender)
                VALUES($p0,$p1,$p2,$p3,$p4,$p5)
                """,link.Id,id,text,grant.PermissionMode,packet.ExpectsReply,packet.Sender);
            db.Exec("INSERT INTO fed_incoming(local,grant_id,request) VALUES($p0,$p1,$p2)",inbox,link.Id,id);
            var policy=link.MemberMode=="client" ? "none" : packet.Sender==null ? "required" :
                InboxItem.ValidateReplyPolicy(packet.ReplyPolicy) ?? (packet.ReplyTo!=null?"none":null);
            new PeerMailRepository(db).QueueIncoming(inbox,window,"peer-mailbox",from.Name+" · "+link.Remote.Name,readMode+text+
                (packet.ReplyTo==null && !packet.ExpectsReply?"\nGROUP_REPLY: "+reply:""),null,packet.ExpectsReply?reply:null,policy);
            db.Exec("UPDATE inbox SET files=$p1,work_state='queued' WHERE id=$p0",inbox,JsonSerializer.Serialize(paths));
            new ChatPostRepository(db).LinkChat(inbox,id,topic.Id,window.Id,window.Name);
        }
        if (packet.ReplyTo==null) new PeerMessageRepository(db).ChargePeerQuota(grant,link.User);
        db.Exec("""
            INSERT INTO fed_group_mail(id,link,post,incoming,packet,target,sender,inbox,delivery)
            VALUES($p0,$p1,$p0,1,$p2,$p3,$p4,$p5,$p6)
            """,id,link.Id,encoded,packet.Recipient,packet.Sender,inbox,inbox==null?"delivered":"accepted");
        return new(id,inbox==null?"delivered":"accepted",inbox==null?null:"queued");
    }
}
