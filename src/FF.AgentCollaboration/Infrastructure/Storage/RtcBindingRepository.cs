using System.Security.Cryptography;
using FF.AgentCollaboration.Domain;
using Microsoft.Data.Sqlite;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class RtcBindingRepository(StoreSession db)
{
    internal List<string> RtcRooms() => db.Read("SELECT value FROM settings WHERE key GLOB 'rtc_room.*'", r => r.GetString(0));

    internal void DeleteRtcRoom(string id) => db.Exec("DELETE FROM settings WHERE key='rtc_room.'||$p0",id);

    internal void RevokeRtcRemote(string room,bool group,string id)
    {
        string endpoint="rtc://"+room;
        if(group)
        {
            if(!db.Read("SELECT 1 FROM fed_group_link WHERE id=$p0 AND endpoint=$p1",_=>true,id,endpoint).Any())return;
            new GroupLinkRepository(db).StopGroupLink(id,"revoked",remote:true);
            db.Exec("UPDATE fed_group_link SET peer_status='revoked',seen=0 WHERE id=$p0",id);
        }
        else if(db.Read("SELECT 1 FROM fed_remote WHERE id=$p0 AND endpoint=$p1",_=>true,id,endpoint).Any())
            new RemotePeerRepository(db).RemoteFailure(id,"对端已撤销协作","revoked");
    }

    internal string AuthorizeRtcBinding(string token,string node,string window,string? group)
    {
        if(group==null)
        {
            string grant=new PeerAccessRepository(db).AuthorizePeer(token,node);
            if(new PeerAccessRepository(db).Grant(grant).WindowId==window) return grant;
        }
        else
        {
            var link=new GroupRosterRepository(db).AuthorizeGroup(group,token,node);
            if(link.InvitedWindow==window && new PeerAccessRepository(db).Grant(link.Id).Status=="approved") return link.Id;
        }
        throw new FederationException(403,"invalid_rtc_grant");
    }

    internal bool RtcBindingActive(string room,bool host,bool group,string id) => host
        ? db.Read("""
            SELECT 1 FROM fed_grant g WHERE g.id=$p0 AND g.status='approved'
            AND (g.kind='group' OR EXISTS (SELECT 1 FROM fed_share s JOIN windows w ON w.id=s.window_id WHERE w.id=g.window_id AND w.closed=0))
            """,_=>true,id).Any()
        : group
            ? db.Read("""
                SELECT 1 FROM fed_group_link l JOIN fed_grant g ON g.id=l.id
                WHERE l.id=$p0 AND l.endpoint=$p1 AND l.peer_status NOT IN ('revoked','rejected') AND g.status IN ('approved','revoked')
                """,_=>true,id,"rtc://"+room).Any()
            : db.Read("""
                SELECT 1 FROM fed_remote r WHERE r.id=$p0 AND r.endpoint=$p1 AND r.status='approved'
                AND (r.contacts_published=1 OR EXISTS(SELECT 1 FROM fed_remote_topic t WHERE t.remote=r.id))
                """,_=>true,id,"rtc://"+room).Any();
}
