using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed record GroupPeerConnection(RemoteConnection Transport,GroupApplication? Application,bool Revoking);
internal sealed record GroupOutgoingFile(string Id,string Name,byte[]? LegacyContent);
internal sealed record GroupPush(GroupExchange Exchange,GroupOutgoingFile[] Files);

internal sealed partial class WorkbenchStore
{
    internal List<string> ActiveGroupConnections() =>
        ReadSnapshot(() => new GroupSyncRepository(Db).ActiveGroupConnections());

    internal GroupPeerConnection? GroupConnection(string id) =>
        ReadSnapshot(() => new GroupSyncRepository(Db).GroupConnection(id));

    internal bool ReceiveGroupSession(string id,GroupSession session) =>
        Atomic(() => new GroupSyncRepository(Db).ReceiveGroupSession(id, session));

    internal bool GroupConnectFailed(string id,bool rejected) =>
        Atomic(() => new GroupSyncRepository(Db).GroupConnectFailed(id, rejected));

    internal bool ExpireGroupConnections() =>
        Atomic(() => new GroupSyncRepository(Db).ExpireGroupConnections());

    internal bool HasHostedGroup(string window) =>
        ReadSnapshot(() => new GroupSyncRepository(Db).HasHostedGroup(window));

    internal GroupPush PrepareGroupPush(string id,string[] track,GroupReceipt? next) =>
        Atomic(() => new GroupSyncRepository(Db).PrepareGroupPush(id, track, next));

    internal GroupExchangeResult ExchangeGroup(string id,string token,string node,string user,GroupExchange pull,out bool changed)
    {
        GroupExchangeResult? result=null;
        bool updated=false;
        Atomic(()=>{
            var link=AuthorizeGroup(id,token,node);
            var grant=Grant(id);
            if (pull.Revoke && grant.Status=="approved") { StopGroupLink(id,"revoked",remote:true); updated=true; }
            if (grant.Status!="approved" || pull.Revoke)
            {
                result=new(GroupStatus(link,Grant(id)),null,[],[]);
                return;
            }
            if (pull.Roster==null) throw new FederationException(400,"invalid_group_roster");
            updated=SetRemoteGroup(link,pull.Roster,user,"approved",pull.Quota,pull.AllowUpload,null,pull.CommandAuthorized);
            link=Group(id);
            updated|=ApplyGroupReceipts(id,pull.Receipts);
            var receipts=GroupReceipts(id,pull.Track);
            if (pull.Message!=null)
            {
                bool known=Read("SELECT 1 FROM fed_group_mail WHERE id=$p0 AND incoming=1",r=>true,pull.Message.Id).Any();
                var accepted=ReceiveGroupMessage(link,pull.Message);
                updated|=!known && accepted.Delivery is "accepted" or "delivered";
                receipts=[..receipts.Where(receipt=>receipt.Id!=accepted.Id),accepted];
            }
            var roster=LocalGroupRoster(link,grant);
            result=new(GroupStatus(link,Grant(id)),roster.Active && link.Remote.Active?GroupQueued(link,roster):null,GroupTracking(id),receipts);
        });
        changed=updated;
        return result!;
    }

    internal bool ReceiveGroupReceipts(string id,GroupReceipt[] receipts) =>
        Atomic(()=>ApplyGroupReceipts(id,receipts));

    internal GroupReceipt ReceiveGroupPull(string id,GroupPacket packet)
    {
        GroupReceipt? receipt=null;
        Atomic(()=>receipt=ReceiveGroupMessage(Group(id),packet));
        return receipt!;
    }

    internal GroupReceipt? CheckGroupPull(string id,GroupPacket packet) =>
        ReadSnapshot(() => new GroupSyncRepository(Db).CheckGroupPull(id, packet));

    internal void CheckGroupPullFile(string id,GroupFileRoute route) =>
        ReadSnapshot(() => new GroupSyncRepository(Db).CheckGroupPullFile(id, route));

    internal bool GroupTerminalAllowed(InboxItem item) =>
        ReadSnapshot(() => new GroupRosterRepository(Db).GroupTerminalAllowed(item));
}
