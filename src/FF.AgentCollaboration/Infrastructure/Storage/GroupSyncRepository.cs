using FF.AgentCollaboration.Domain;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class GroupSyncRepository(StoreSession db)
{
    internal List<string> ActiveGroupConnections() => db.Read("""
        SELECT l.id FROM fed_group_link l JOIN fed_grant g ON g.id=l.id
        WHERE l.endpoint IS NOT NULL AND l.peer_status NOT IN ('revoked','rejected')
        AND (g.status='approved' OR (g.status='revoked' AND l.claim IS NOT NULL))
        """,r=>r.GetString(0));

    internal GroupPeerConnection? GroupConnection(string id)
    {
        var link=new GroupRosterRepository(db).Group(id);
        var grant=new PeerAccessRepository(db).Grant(id);
        if (link.Endpoint==null || link.RemoteStatus is "revoked" or "rejected") return null;
        var transport=new RemoteConnection(id,link.InvitedWindow,link.Endpoint,link.Pin!,link.Node,link.Share,link.Claim!,
            link.Token,link.RemoteStatus,grant.Purpose,0,false);
        var application=link.Share==null?null:new GroupApplication(id,link.Claim!,grant.Purpose,Advertise(link,new GroupRosterRepository(db).LocalGroupRoster(link,grant)),
            link.SuggestedMember,link.MemberMode=="all" && link.SuggestedMember==null);
        return new(transport,application,grant.Status=="revoked");
    }

    internal bool ReceiveGroupSession(string id,GroupSession session)
    {
        bool changed=false;
        var link=new GroupRosterRepository(db).Group(id);
        if (session==null || session.Id!=id || session.Node!=link.Node ||
            session.Status is not ("pending" or "approved" or "rejected" or "revoked"))
            throw new FederationException(409,"invalid_group_session");
        if (session.Token!=null && (!FederationPolicy.IsSecret(session.Token) || session.Status!="approved"))
            throw new FederationException(409,"invalid_group_session");
        if (link.Token==null && session.Token==null && session.Status=="approved")
            throw new FederationException(409,"invalid_group_session");
        changed=new GroupLinkRepository(db).SetRemoteGroup(link,session.Roster,FederationPolicy.Name(session.User),session.Status,session.Quota,
            session.AllowUpload,session.Token,session.CommandAuthorized);
        if (link.RemoteStatus is "applying" or "pending" && session.Status is "approved" or "rejected")
            new PeerMailRepository(db).Mail(link.Topic,"permission",link.Id,InboxItem.ChatUser,session.User,
                $"{session.User} 已{(session.Status=="approved"?"同意":"拒绝")}你与「{session.Roster.Name}」的小组协作申请。"+
                (session.Status=="approved" && session.CommandAuthorized?"对方已开启指挥授权。":""));
        return changed;
    }

    internal bool GroupConnectFailed(string id,bool rejected)
    {
        if (rejected)
        {
            // 撤回可能先于对端收到申请。对端找不到申请时仍保留本机的撤回结果。
            string status=new PeerAccessRepository(db).Grant(id).Status=="revoked"?"revoked":"rejected";
            new GroupLinkRepository(db).StopGroupLink(id,status);
            return db.Exec("UPDATE fed_group_link SET peer_status=$p1,seen=0 WHERE id=$p0 AND peer_status!=$p1",id,status)>0;
        }
        return db.Exec("UPDATE fed_group_link SET seen=0 WHERE id=$p0 AND seen!=0",id)>0;
    }

    internal bool ExpireGroupConnections() => db.Exec("UPDATE fed_group_link SET seen=0 WHERE seen!=0 AND seen<=unixepoch()-12")>0;

    internal bool HasHostedGroup(string window) =>
        db.Read("""
            SELECT 1 FROM fed_group_link l JOIN fed_grant g ON g.id=l.id
            WHERE l.endpoint IS NULL AND (l.invited_window=$p0 OR g.window_id=$p0) AND g.status='approved' LIMIT 1
            """,r=>true,window).Any();

    // A client discloses reply addresses only. Older peers require one member on an active roster.
    private GroupRoster Advertise(GroupRosterRepository.GroupLink link,GroupRoster roster)
    {
        if (!roster.RepliesOnly) return roster;
        var senders=db.Read("""
            SELECT DISTINCT sender FROM fed_group_mail WHERE link=$p0 AND incoming=0 AND sender IS NOT NULL
            """,r=>r.GetString(0),link.Id).ToHashSet();
        var addresses=roster.Members.Where(m=>senders.Contains(m.Id))
            .Select(m=>new GroupMember(m.Id,m.Name,"agent",false)).ToArray();
        return roster with {Members=addresses.Length==0 ? [new(roster.Leader,"接入方","agent",false)] : addresses};
    }

    internal GroupPush PrepareGroupPush(string id,string[] track,GroupReceipt? next)
    {
        var link=new GroupRosterRepository(db).Group(id);
        var grant=new PeerAccessRepository(db).Grant(id);
        var roster=new GroupRosterRepository(db).LocalGroupRoster(link,grant);
        bool ready=roster.Active && link.Remote.Active && link.RemoteStatus=="approved";
        GroupPacket? packet=ready?new GroupReceiptRepository(db).GroupQueued(link,roster):null;
        var receipts=new GroupReceiptRepository(db).GroupReceipts(id,track);
        if (next!=null) receipts=[..receipts,next];
        var files=packet==null?[]:new GroupFileRepository(db).OutgoingGroupFiles(packet.Id);
        return new(new(Advertise(link,roster),PeerQuota.From(grant),grant.GroupAllowsUpload,grant.Status=="revoked",
            packet,new GroupReceiptRepository(db).GroupTracking(id),receipts,grant.CommandAuthorized),files);
    }

    internal GroupReceipt? CheckGroupPull(string id,GroupPacket packet)
    {
        var link=new GroupRosterRepository(db).Group(id);
        var saved=new GroupReceiptRepository(db).GroupReceipts(id,[packet.Id]).SingleOrDefault();
        if (saved!=null) return saved;
        return new GroupReceiptRepository(db).GroupPacketDenial(link,new PeerAccessRepository(db).Grant(id),packet) is string denied?new(packet.Id,denied,null):null;
    }

    internal void CheckGroupPullFile(string id,GroupFileRoute route) => new GroupFileRepository(db).CheckGroupIncomingFile(new GroupRosterRepository(db).Group(id),route);
}
