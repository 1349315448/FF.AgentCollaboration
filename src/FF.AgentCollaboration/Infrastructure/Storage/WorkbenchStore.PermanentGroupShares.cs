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
            var members = SelectGroupMembers(leader, selection.Members, selection.MemberMode);
            CheckPeerPolicy(selection.Policy, share.Permission);
            var proposal = selection with { Members = members, SuggestedMember = null, CommandAuthorized = false };
            Exec("INSERT INTO fed_group_share(token_hash,window_id,parent_token,selection) VALUES($p0,$p1,$p2,$p3)",
                Hash(token),id,share.Token,GroupEncode(proposal));
        });
        return token;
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
