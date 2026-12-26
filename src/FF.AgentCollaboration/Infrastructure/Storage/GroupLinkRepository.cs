using System.Security.Cryptography;
using System.Text.Json;
using FF.AgentCollaboration.Domain;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class GroupLinkRepository(StoreSession db)
{
    internal string StartGroupCollaboration(string topic,string endpoint,string pin,string node,string window,string token,
        string purpose,GroupSelection selection,string? remoteTopic,string? previewName)
    {
        string id=Guid.NewGuid().ToString("N");
        string name=string.IsNullOrWhiteSpace(previewName)?"":WorkbenchInput.Text(previewName,"对方小组名称",100);
        var leader=new ChatRouteRepository(db).ExternalLeader(topic);
        if (node==new PeerAccessRepository(db).FederationNode().NodeId) throw new WorkbenchError("请选择另一台工作台的小组",WorkbenchFailure.Conflict);
        if (selection.RestoreId is { } restore) new GroupInvitationRepository(db).RequireGroupRestore(restore,topic,node,window,pin,remoteTopic);
        var existing=db.Read("""
            SELECT l.id,l.pin FROM fed_group_link l JOIN fed_grant g ON g.id=l.id
            WHERE l.topic=$p0 AND l.peer_node=$p1 AND l.endpoint IS NOT NULL
              AND (l.invited_window=$p2 OR json_extract(l.roster,'$.topic')=$p3)
              AND g.status='approved' AND l.peer_status NOT IN ('revoked','rejected')
            """,r=>(Id:r.GetString(0),Pin:r.GetString(1)),topic,node,window,remoteTopic).SingleOrDefault();
        if (existing.Id!=null)
        {
            if (selection.RestoreId!=null && selection.RestoreId!=existing.Id)
                throw new WorkbenchError("新链接与当前协作不匹配",WorkbenchFailure.Conflict);
            if (!string.Equals(existing.Pin,pin,StringComparison.OrdinalIgnoreCase))
                throw new FederationException(409,"certificate_changed");
            id=existing.Id;
            db.Exec("""
                UPDATE fed_group_link SET endpoint=$p1,share=CASE WHEN peer_status='applying' THEN $p2 ELSE share END,
                  seen=0 WHERE id=$p0
                """,id,endpoint,token);
            return id;
        }
        if (selection.RestoreId!=null) throw new WorkbenchError("原协作已失效",WorkbenchFailure.Conflict);
        if (selection.MemberMode=="client") selection=GroupSelection.Client with {SuggestedMember=selection.SuggestedMember};
        var members=new GroupRosterRepository(db).SelectGroupMembers(leader,selection.Members,selection.MemberMode=="client"?"all":selection.MemberMode);
        CheckGroupDuplicate(topic,node,remoteTopic,window);
        PeerGrantRepository.CheckPeerPolicy(selection.Policy,"read_write");
        db.Exec("""
            INSERT INTO fed_grant(id,window_id,node,name,ip,purpose,status,claim_hash,kind)
            VALUES($p0,$p1,$p2,'','',$p3,'pending',$p4,'group')
            """,id,leader.Id,node,purpose,WindowRepository.Hash(WindowRepository.NewGrant()));
        new PeerGrantRepository(db).SavePeerPolicy(id,selection.Policy);
        db.Exec("""
            INSERT INTO fed_group_link(id,topic,invited_window,peer_node,roster,peer_status,members,endpoint,pin,share,claim,member_mode,suggested_member,expires_at)
            VALUES($p0,$p1,$p2,$p3,$p4,'applying',$p5,$p6,$p7,$p8,$p9,$p10,$p11,$p12)
            """,id,topic,window,node,GroupRosterRepository.GroupEncode(new GroupRoster(remoteTopic??"",name,window,[],false)),GroupRosterRepository.GroupEncode(members),endpoint,pin,token,WindowRepository.NewGrant(),selection.MemberMode??"legacy",
            selection.SuggestedMember==null?null:WorkbenchInput.Id(selection.SuggestedMember),selection.ExpiresAt);
        new PeerMailRepository(db).Mail(topic,"group-application",id,leader.Id,"我",purpose);
        return id;
    }

    internal void CheckGroupDuplicate(string topic,string node,string? remoteTopic,string window,string? except=null)
    {
        if (db.Read("""
            SELECT 1 FROM fed_group_link l JOIN fed_grant g ON g.id=l.id
            WHERE l.topic=$p0 AND l.peer_node=$p1 AND l.id IS NOT $p4 AND g.status IN ('pending','approved')
              AND l.peer_status NOT IN ('revoked','rejected') AND
              (($p2 IS NULL AND l.invited_window=$p3) OR json_extract(l.roster,'$.topic')=$p2)
            LIMIT 1
            """,r=>true,topic,node,remoteTopic,window,except).Any())
            throw new FederationException(409,"group_link_exists");
    }

    internal string? GroupClaimGrant(string id,string claim,string node)
    {
        var matches=db.Read("""
            SELECT g.salt FROM fed_grant g JOIN fed_group_link l ON l.id=g.id
            WHERE g.id=$p0 AND g.claim_hash=$p1 AND g.node=$p2 AND l.endpoint IS NULL
            """,r=>Optional(r,0),WorkbenchInput.Id(id),WindowRepository.Hash(claim),node);
        if (matches.Count!=1) throw new FederationException(403,"invalid_claim");
        return matches[0];
    }

    internal GroupSession ClaimGroupCollaboration(string id,string claim,string node,bool withdraw=false)
    {
        GroupSession? result=null;
        string? salt=GroupClaimGrant(id,claim,node);
        var grant=new PeerAccessRepository(db).Grant(id);
        if (withdraw && grant.Status is "pending" or "approved")
        {
            StopGroupLink(id,"revoked");
            grant=new PeerAccessRepository(db).Grant(id);
        }
        string? token=salt==null || grant.Status!="approved"?null:
            Convert.ToHexString(HMACSHA256.HashData(Convert.FromHexString(salt),Convert.FromHexString(claim)));
        if (token!=null) db.Exec("UPDATE fed_grant SET token_hash=$p1 WHERE id=$p0 AND token_hash IS NULL",id,WindowRepository.Hash(token));
        var link=new GroupRosterRepository(db).Group(id);
        result=new GroupRosterRepository(db).GroupStatus(link,grant,token);
        return result!;
    }

    internal void DecideGroupCollaboration(string id,GroupSelection selection)
    {
        if (selection.Policy==null) throw new WorkbenchError("请选择常驻协作权限");
        var link=new GroupRosterRepository(db).Group(id);
        var grant=new PeerAccessRepository(db).Grant(id);
        string action=selection.Policy.Action;
        if (action is "revoke" or "reject")
        {
            if (!(action=="revoke" && grant.Status=="approved" || action=="reject" && grant.Status=="pending"))
                throw new FederationException(409,"invalid_transition");
            StopGroupLink(id,action=="reject"?"rejected":"revoked");
            return;
        }
        if (link.MemberMode=="client")
        {
            if (grant.Status!="approved" || link.Endpoint==null || selection.CommandAuthorized)
                throw new WorkbenchError("当前接入不能直接开启指挥授权",WorkbenchFailure.Forbidden);
            if (action=="configure" && selection.MemberMode=="client")
            {
                db.Exec("UPDATE fed_grant SET paused=$p1 WHERE id=$p0",id,selection.Policy.Paused);
                new GroupMailRepository(db).RecheckGroupInbox(link,new PeerAccessRepository(db).Grant(id));
                return;
            }
            if (action!="open" || link.RemoteStatus!="approved" || selection.MemberMode is not ("all" or "selected"))
                throw new WorkbenchError("请明确选择要向对方开放的成员",WorkbenchFailure.Forbidden);
            action="configure";
        }
        if (action=="approve" && link.Proposal?.MemberMode=="selected" && selection.CommandAuthorized)
            throw new WorkbenchError("指定成员的邀请不能同时授权全组指挥",WorkbenchFailure.Forbidden);
        if (action=="approve" || action=="configure" && selection.ExpiresAt!=link.ExpiresAt)
            GroupInvitationRepository.CheckCooperationDeadline(selection);
        if (action=="configure" && grant.Status=="approved" && selection.CommandAuthorized!=grant.CommandAuthorized)
        {
            if (selection.CommandAuthorized)
            {
                var currentLeader=new ChatRouteRepository(db).ExternalLeader(link.Topic);
                if (link.ReviewRequired || currentLeader.Id!=grant.WindowId)
                    throw new WorkbenchError("请先重新确认该小组的协作权限",WorkbenchFailure.Conflict);
                new GroupRosterRepository(db).SelectGroupMembers(currentLeader,[],"all");
            }
            // Switching the override never rewrites the policy it will fall back to.
            db.Exec("UPDATE fed_grant SET command_authorized=$p1 WHERE id=$p0",id,selection.CommandAuthorized);
            new GroupMailRepository(db).RecheckGroupInbox(link,new PeerAccessRepository(db).Grant(id));
            return;
        }
        var leader=new ChatRouteRepository(db).ExternalLeader(link.Topic);
        var members=new GroupRosterRepository(db).SelectGroupMembers(leader,selection.Members,selection.MemberMode);
        if (selection.CommandAuthorized && selection.MemberMode!="all") new GroupRosterRepository(db).SelectGroupMembers(leader,[],"all");
        if (!(action=="approve" && grant.Status=="pending" || action=="configure" && grant.Status=="approved"))
            throw new FederationException(409,"invalid_transition");
        if (action=="approve" && link.Proposal is {MemberMode:"selected"} proposal &&
            (selection.MemberMode!="selected" || members.Except(proposal.Members).Any()))
            throw new WorkbenchError("只能同意此链接已指定的成员",WorkbenchFailure.Forbidden);
        string permission = action=="approve" && link.Endpoint==null
            ? (new PeerAccessRepository(db).Share(link.InvitedWindow)?.Permission ?? throw new FederationException(409,"sharing_disabled"))
            : "read_write";
        PeerGrantRepository.CheckPeerPolicy(selection.Policy,permission);
        if (selection.Policy.Paused || (grant.PermissionMode=="read_write" && selection.Policy.PermissionMode=="read_only"))
            new PeerMailRepository(db).WithdrawPeerInbox(id);
        db.Exec("UPDATE fed_group_link SET members=$p1,member_mode=$p2,expires_at=$p3,review_required=0 WHERE id=$p0",id,GroupRosterRepository.GroupEncode(members),selection.MemberMode??"legacy",selection.ExpiresAt);
        db.Exec("UPDATE fed_grant SET window_id=$p1 WHERE id=$p0",id,leader.Id);
        new PeerGrantRepository(db).SavePeerPolicy(id,selection.Policy,selection.CommandAuthorized);
        new GroupMailRepository(db).RecheckGroupInbox(new GroupRosterRepository(db).Group(id),new PeerAccessRepository(db).Grant(id));
    }

    internal void StopGroupLink(string id,string status,bool remote=false)
    {
        var grant=new PeerAccessRepository(db).Grant(id);
        var link=new GroupRosterRepository(db).Group(id);
        if(grant.Status=="approved" && status=="revoked" && link.RemoteStatus=="approved")
        {
            string group=link.Remote.Name;
            string text=remote?$"{link.User} 已解除「{group}」与你的小组协作。":$"已解除与「{group}」的小组协作。";
            new PeerMailRepository(db).Mail(link.Topic,"permission",id,InboxItem.ChatUser,remote?link.User:"协作平台",text);
        }
        new PeerMailRepository(db).WithdrawPeerInbox(id);
        db.Exec("UPDATE fed_grant SET status=$p1 WHERE id=$p0",id,status);
        db.Exec("UPDATE fed_group_mail SET delivery='blocked' WHERE link=$p0 AND incoming=0 AND delivery='pending'",id);
        db.Exec("DELETE FROM fed_send_file WHERE dispatch IN (SELECT id FROM fed_group_mail WHERE link=$p0 AND incoming=0)",id);
    }

    internal bool SetRemoteGroup(GroupRosterRepository.GroupLink link,GroupRoster roster,string user,string status,PeerQuota? quota,bool upload,string? token,bool commandAuthorized)
    {
        GroupRosterRepository.CheckRemoteRoster(roster);
        if (link.Remote.Topic.Length>0 && link.Remote.Topic!=roster.Topic)
            throw new FederationException(409,"group_link_conflict");
        if (status=="approved" && link.RemoteStatus!="approved")
            CheckGroupDuplicate(link.Topic,link.Node,roster.Topic,link.InvitedWindow,link.Id);
        var packed=GroupRosterRepository.GroupEncode(CleanPeerActivity(roster,status=="approved"));
        bool change=db.Exec("""
            UPDATE fed_group_link SET peer_user=$p1,roster=$p2,peer_status=$p3,peer_quota=$p4,peer_upload=$p5,
              token=coalesce($p6,token),share=NULL,seen=unixepoch(),peer_command_authorized=$p7
            WHERE id=$p0 AND (peer_user!=$p1 OR roster!=$p2 OR peer_status!=$p3 OR peer_quota IS NOT $p4
               OR peer_upload!=$p5 OR ($p6 IS NOT NULL AND token IS NOT $p6) OR peer_command_authorized!=$p7 OR seen<=unixepoch()-12)
            """,link.Id,user,packed,status,quota==null?null:GroupRosterRepository.GroupEncode(quota),upload,token,commandAuthorized && status=="approved")>0;
        if (!change) db.Exec("UPDATE fed_group_link SET seen=unixepoch() WHERE id=$p0",link.Id);
        if (status is "revoked" or "rejected") StopGroupLink(link.Id,status,remote:true);
        else if (change) new GroupMailRepository(db).RecheckGroupInbox(new GroupRosterRepository(db).Group(link.Id),new PeerAccessRepository(db).Grant(link.Id));
        return change;
    }

    internal static GroupRoster CleanPeerActivity(GroupRoster roster, bool approved) =>
        roster with { Members = roster.Members.Select(member => member with
        {
            Activity = PeerActivity.Normalize(approved && roster.Active && member.Online,member.Activity)
        }).ToArray() };
}
