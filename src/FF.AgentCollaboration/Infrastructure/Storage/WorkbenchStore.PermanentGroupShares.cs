using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializeGroupShares()
    {
        Exec("""
            CREATE TABLE IF NOT EXISTS fed_group_share(
                token_hash TEXT PRIMARY KEY, window_id TEXT NOT NULL, parent_token TEXT NOT NULL, selection TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS fed_group_invite(
                id TEXT PRIMARY KEY, topic TEXT NOT NULL, window_id TEXT NOT NULL, token_hash TEXT NOT NULL UNIQUE,
                purpose TEXT NOT NULL, connection TEXT NOT NULL, expires_at INTEGER
            );
            CREATE INDEX IF NOT EXISTS fed_group_invite_topic ON fed_group_invite(topic);
            CREATE TRIGGER IF NOT EXISTS remove_group_invite AFTER DELETE ON fed_group_share
            BEGIN DELETE FROM fed_group_invite WHERE token_hash=OLD.token_hash; END;
            CREATE INDEX IF NOT EXISTS fed_group_senders ON fed_group_mail(link,incoming,sender);
            DELETE FROM fed_group_share WHERE NOT EXISTS (
                SELECT 1 FROM fed_share s WHERE s.window_id=fed_group_share.window_id AND s.token=fed_group_share.parent_token
            );
            """);
        if (!Read("PRAGMA table_info(fed_group_link)",r=>r.GetString(1)).Contains("proposal"))
            Exec("ALTER TABLE fed_group_link ADD COLUMN proposal TEXT");
    }

    internal string CreateGroupShare(string id, GroupSelection selection)
    {
        string token = NewGrant();
        Atomic(() =>
        {
            var leader = Window(id);
            RequireExternalLeader(leader);
            if (DedicatedReader(id))
                throw new WorkbenchError("请先退出组长的专用审阅模式");
            var share = Share(id) ?? throw new WorkbenchError("请先开启组长的外部协作");
            if (selection?.Policy == null || selection.MemberMode is not ("all" or "selected"))
                throw new WorkbenchError("请选择分享范围和权限");
            CheckCooperationDeadline(selection);
            var members = SelectGroupMembers(leader, selection.Members, selection.MemberMode);
            CheckPeerPolicy(selection.Policy, share.Permission);
            var proposal = selection with { Members = members, SuggestedMember = null, CommandAuthorized = false };
            Exec("INSERT INTO fed_group_share(token_hash,window_id,parent_token,selection) VALUES($p0,$p1,$p2,$p3)",
                Hash(token),id,share.Token,GroupEncode(proposal));
        });
        return token;
    }

    private static void CheckCooperationDeadline(GroupSelection selection)
    {
        if (selection.ExpiresAt is long end && end<=DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new WorkbenchError("合作截止时间已过，请调整截止时间后重试",WorkbenchFailure.Conflict);
    }

    private const string InvitationRows="""
        SELECT i.id,i.window_id,i.topic,i.purpose,i.connection,s.selection,i.expires_at,i.token_hash
        FROM fed_group_invite i JOIN fed_group_share s ON i.token_hash=s.token_hash AND s.window_id=i.window_id
        JOIN fed_share parent ON parent.window_id=s.window_id AND parent.token=s.parent_token
        """;

    private static GroupInvitation ReadInvitation(Microsoft.Data.Sqlite.SqliteDataReader r) =>
        new(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),
            GroupDecode<GroupSelection>(r.GetString(5)),r.IsDBNull(6)?null:r.GetInt64(6));

    internal List<GroupInvitation> Invitations(string topic) =>
        Read(InvitationRows+" WHERE i.topic=$p0 ORDER BY i.rowid DESC",ReadInvitation,topic);

    internal (GroupInvitation Record,string Hash) Invitation(string id) =>
        Read(InvitationRows+" WHERE i.id=$p0",r=>(ReadInvitation(r),r.GetString(7)),id)
            .SingleOrDefault() is { Item1:not null } row ? row :
            throw new WorkbenchError("邀请已停用或原分享已变更",WorkbenchFailure.NotFound);

    internal void DropGroupToken(string token) => Exec("DELETE FROM fed_group_share WHERE token_hash=$p0",Hash(token));

    internal void StopInvitation(string id) => Atomic(() =>
        Exec("DELETE FROM fed_group_share WHERE token_hash=(SELECT token_hash FROM fed_group_invite WHERE id=$p0)",id));

    // Only rotate the scoped credential after signing succeeds. A concurrent revoke wins.
    internal void SaveInvitation(GroupInvitation invite,string token,string? prior) => Atomic(() =>
    {
        var leader=Window(invite.WindowId);
        RequireExternalLeader(leader);
        CheckCooperationDeadline(invite.Selection);
        SelectGroupMembers(leader,invite.Selection.Members,invite.Selection.MemberMode);
        string hash=Hash(token);
        if (leader.TopicId!=invite.TopicId || DedicatedReader(leader.Id) || !Read("""
            SELECT 1 FROM fed_group_share s JOIN fed_share p ON p.window_id=s.window_id AND p.token=s.parent_token
            WHERE s.token_hash=$p0 AND s.window_id=$p1 AND (p.permission='read_write' OR $p2='read_only')
            """,_=>true,hash,leader.Id,invite.Selection.Policy.PermissionMode).Any())
            throw new WorkbenchError("分享配置已变化，请刷新后重试",WorkbenchFailure.Conflict);
        if (prior!=null && Exec("""
            DELETE FROM fed_group_share WHERE token_hash=$p0 AND EXISTS(
                SELECT 1 FROM fed_group_invite WHERE id=$p1 AND token_hash=$p0 AND window_id=$p2 AND topic=$p3)
            """,prior,invite.Id,leader.Id,leader.TopicId)!=1)
            throw new WorkbenchError("邀请已停用或已重新生成，请刷新",WorkbenchFailure.Conflict);
        Exec("""
            INSERT INTO fed_group_invite(id,topic,window_id,token_hash,purpose,connection,expires_at)
            VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6)
            """,invite.Id,leader.TopicId,leader.Id,hash,invite.Purpose,invite.Connection,invite.ExpiresAt);
    });

    internal (string Topic,string Purpose) RestoreContext(string id)
    {
        var link=Group(id);
        var grant=Grant(id);
        if (link.Endpoint==null || grant.Status!="approved" || link.RemoteStatus is "rejected" or "revoked")
            throw new WorkbenchError("此协作不能恢复",WorkbenchFailure.Conflict);
        return (link.Topic,grant.Purpose);
    }

    internal void RequireGroupRestore(string id,string topic,string node,string window,string pin,string? remoteTopic)
    {
        var link=Group(id);
        if (RestoreContext(id).Topic!=topic || link.Node!=node || link.InvitedWindow!=window ||
            (remoteTopic!=null && link.Remote.Topic.Length>0 && link.Remote.Topic!=remoteTopic))
            throw new WorkbenchError("请粘贴原工作台同一小组的分享链接",WorkbenchFailure.Conflict);
        if (!string.Equals(link.Pin,pin,StringComparison.OrdinalIgnoreCase))
            throw new WorkbenchError("对方证书已变化，请先核对身份",WorkbenchFailure.Conflict);
    }

    private (string Window, GroupSelection? Proposal) ResolveGroupShare(string token)
    {
        var match = Read("""
            SELECT w.id, scope.selection
            FROM fed_share s JOIN windows w ON w.id=s.window_id AND w.closed=0
            JOIN topics t ON t.id=w.topic_id AND t.leader_window_id=w.id AND t.status='active'
            LEFT JOIN fed_group_share scope ON scope.window_id=s.window_id AND scope.parent_token=s.token AND scope.token_hash=$p1
            WHERE s.token=$p0 OR scope.token_hash IS NOT NULL
            """,r=>(Window:r.GetString(0),Proposal:r.IsDBNull(1)?null:GroupDecode<GroupSelection>(r.GetString(1))),token,Hash(token)).SingleOrDefault();
        if (match.Window == null) throw new FederationException(403,"invalid_share");
        return match;
    }
}
