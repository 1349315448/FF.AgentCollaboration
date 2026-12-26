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

    internal string CreateGroupShare(string id, GroupSelection selection) =>
        Atomic(() => new GroupInvitationRepository(Db).CreateGroupShare(id, selection));

    internal List<GroupInvitation> Invitations(string topic) =>
        ReadSnapshot(() => new GroupInvitationRepository(Db).Invitations(topic));

    internal (GroupInvitation Record,string Hash) Invitation(string id) =>
        ReadSnapshot(() => new GroupInvitationRepository(Db).Invitation(id));

    internal void DropGroupToken(string token) =>
        Atomic(() => new GroupInvitationRepository(Db).DropGroupToken(token));

    internal void StopInvitation(string id) =>
        Atomic(() => new GroupInvitationRepository(Db).StopInvitation(id));

    internal void SaveInvitation(GroupInvitation invite,string token,string? prior) =>
        Atomic(() => new GroupInvitationRepository(Db).SaveInvitation(invite, token, prior));

    internal (string Topic,string Purpose) RestoreContext(string id) =>
        ReadSnapshot(() => new GroupInvitationRepository(Db).RestoreContext(id));

    internal void RequireGroupRestore(string id,string topic,string node,string window,string pin,string? remoteTopic) =>
        ReadSnapshot(() => new GroupInvitationRepository(Db).RequireGroupRestore(id, topic, node, window, pin, remoteTopic));

    private (string Window, GroupSelection? Proposal) ResolveGroupShare(string token) =>
        ReadSnapshot(() => new GroupInvitationRepository(Db).ResolveGroupShare(token));
}
