using System.Security.Cryptography;
using System.Text.Json;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializeGroupCollaboration()
    {
        Exec("""
            CREATE TABLE IF NOT EXISTS fed_group_link(
                id TEXT PRIMARY KEY, topic TEXT NOT NULL, invited_window TEXT NOT NULL, peer_node TEXT NOT NULL,
                peer_user TEXT NOT NULL DEFAULT '', roster TEXT NOT NULL, peer_status TEXT NOT NULL,
                members TEXT NOT NULL, peer_quota TEXT, peer_upload INTEGER NOT NULL DEFAULT 0,
                endpoint TEXT, pin TEXT, share TEXT, claim TEXT, token TEXT, seen INTEGER NOT NULL DEFAULT 0,
                review_required INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS fed_group_topic ON fed_group_link(topic,peer_node);
            CREATE TABLE IF NOT EXISTS fed_group_mail(
                id TEXT PRIMARY KEY, link TEXT NOT NULL, post TEXT NOT NULL, incoming INTEGER NOT NULL,
                packet TEXT NOT NULL, target TEXT, sender TEXT, inbox TEXT, delivery TEXT NOT NULL,
                work TEXT, checked INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS fed_group_mail_link ON fed_group_mail(link,incoming,delivery,checked);
            CREATE UNIQUE INDEX IF NOT EXISTS fed_group_mail_inbox ON fed_group_mail(inbox) WHERE inbox IS NOT NULL;
            CREATE TABLE IF NOT EXISTS fed_group_upload(
                file TEXT PRIMARY KEY, message TEXT NOT NULL, sender TEXT, recipient TEXT
            );
            CREATE TRIGGER IF NOT EXISTS fed_groups_review_after_leader_change AFTER UPDATE OF leader_window_id ON topics
                WHEN OLD.leader_window_id IS NOT NEW.leader_window_id
            BEGIN
                UPDATE fed_group_link SET review_required=1 WHERE topic=NEW.id;
                UPDATE inbox SET wake_requested=0,acknowledged=1 WHERE state='pending' AND id IN (
                    SELECT m.inbox FROM fed_group_mail m JOIN fed_group_link l ON l.id=m.link
                    WHERE l.topic=NEW.id AND m.incoming=1
                );
            END;
            UPDATE fed_group_link SET seen=0;
            """);
        var columns=Read("PRAGMA table_info(fed_group_link)",r=>r.GetString(1));
        if (!columns.Contains("expires_at")) Exec("ALTER TABLE fed_group_link ADD COLUMN expires_at INTEGER");
        if (!columns.Contains("member_mode")) Exec("ALTER TABLE fed_group_link ADD COLUMN member_mode TEXT NOT NULL DEFAULT 'legacy'");
        if (!columns.Contains("suggested_member")) Exec("ALTER TABLE fed_group_link ADD COLUMN suggested_member TEXT");
        if (!columns.Contains("peer_command_authorized"))
            Exec("ALTER TABLE fed_group_link ADD COLUMN peer_command_authorized INTEGER NOT NULL DEFAULT 0");
        var grantColumns=Read("PRAGMA table_info(fed_grant)",r=>r.GetString(1));
        if (!grantColumns.Contains("command_authorized"))
            Exec("ALTER TABLE fed_grant ADD COLUMN command_authorized INTEGER NOT NULL DEFAULT 0");
        if (!grantColumns.Contains("kind"))
            Exec("""
                ALTER TABLE fed_grant ADD COLUMN kind TEXT NOT NULL DEFAULT 'agent';
                DROP INDEX fed_open_peer;
                CREATE UNIQUE INDEX fed_open_peer ON fed_grant(window_id,node)
                    WHERE kind='agent' AND status IN ('pending','approved');
                """);
        InitializeGroupShares();
        Exec("""
            INSERT INTO fed_mail(topic,kind,source,target,label,body)
            SELECT l.topic,'group-application',l.id,l.invited_window,l.peer_user,
                l.peer_user||' 的「'||json_extract(l.roster,'$.name')||'」申请小组合作。'||char(10)||'用途：'||g.purpose
            FROM fed_group_link l JOIN fed_grant g ON g.id=l.id
            WHERE l.endpoint IS NULL AND g.status='pending'
              AND NOT EXISTS(SELECT 1 FROM fed_mail m WHERE m.kind='group-application' AND m.source=l.id)
            """);
        Exec("""
            INSERT INTO fed_mail(topic,kind,source,target,label,body,created)
            SELECT l.topic,'group-application',l.id,g.window_id,'我',g.purpose,
                coalesce((SELECT min(m.created) FROM fed_mail m WHERE m.topic=l.topic AND m.source=l.id),CURRENT_TIMESTAMP)
            FROM fed_group_link l JOIN fed_grant g ON g.id=l.id
            WHERE l.endpoint IS NOT NULL
              AND NOT EXISTS(SELECT 1 FROM fed_mail m WHERE m.topic=l.topic AND m.kind='group-application' AND m.source=l.id)
            """);
    }

    private GroupRosterRepository.GroupLink Group(string id) =>
        ReadSnapshot(() => new GroupRosterRepository(Db).Group(id));

    private GroupRoster LocalGroupRoster(GroupRosterRepository.GroupLink link,PeerGrant grant,List<AgentWindow>? agents=null) =>
        ReadSnapshot(() => new GroupRosterRepository(Db).LocalGroupRoster(link, grant, agents));

    internal string StartGroupCollaboration(string topic,string endpoint,string pin,string node,string window,string token,
        string purpose,GroupSelection selection,string? remoteTopic,string? previewName) =>
        Atomic(() => new GroupLinkRepository(Db).StartGroupCollaboration(topic, endpoint, pin, node, window, token, purpose, selection, remoteTopic, previewName));

    private void CheckGroupDuplicate(string topic,string node,string? remoteTopic,string window,string? except=null) =>
        ReadSnapshot(() => new GroupLinkRepository(Db).CheckGroupDuplicate(topic, node, remoteTopic, window, except));

    internal GroupSession ApplyGroupCollaboration(string share,string node,string user,string ip,GroupApplication input)
    {
        string id=WorkbenchInput.Id(input.Id);
        if (!FederationPolicy.IsSecret(input.Claim) || node==FederationNode().NodeId)
            throw new FederationException(403,"invalid_claim");
        string purpose=WorkbenchInput.Text(input.Purpose,"申请用途",300);
        GroupRosterRepository.CheckRemoteRoster(input.Roster);
        Atomic(()=>{
            var (window,proposal)=ResolveGroupShare(share);
            var leader=Window(window);
            if (DedicatedReader(leader.Id)) throw new FederationException(403,"group_reader_unavailable");
            var prior=Read("SELECT 1 FROM fed_group_link WHERE id=$p0",r=>true,id).Any();
            if (prior)
            {
                var accepted=Group(id);
                if (accepted.Topic!=leader.TopicId || accepted.Remote.Topic!=input.Roster.Topic)
                    throw new FederationException(409,"group_link_conflict");
                GroupClaimGrant(id,input.Claim,node);
                return;
            }
            CheckGroupDuplicate(leader.TopicId,node,input.Roster.Topic,input.Roster.Leader);
            Exec("""
                INSERT INTO fed_grant(id,window_id,node,name,ip,purpose,status,claim_hash,kind)
                VALUES($p0,$p1,$p2,$p3,$p4,$p5,'pending',$p6,'group')
                """,id,leader.Id,node,user,ip,purpose,Hash(input.Claim));
            Exec("""
                INSERT INTO fed_group_link(id,topic,invited_window,peer_node,peer_user,roster,peer_status,members,suggested_member,member_mode,proposal)
                VALUES($p0,$p1,$p2,$p3,$p4,$p5,'approved','[]',$p6,$p7,$p8)
                """,id,leader.TopicId,window,node,user,GroupRosterRepository.GroupEncode(GroupLinkRepository.CleanPeerActivity(input.Roster,false)),
                proposal==null&&input.SuggestedMember!=null?WorkbenchInput.Id(input.SuggestedMember):null,
                proposal?.MemberMode??(input.FullGroup && input.SuggestedMember==null?"all":"legacy"),proposal==null?null:GroupRosterRepository.GroupEncode(proposal));
            Mail(leader.TopicId,"group-application",id,window,user,
                $"{user} 的「{input.Roster.Name}」申请与「{Topic(leader.TopicId).Name}」合作。\n用途：{purpose}");
        });
        return ClaimGroupCollaboration(id,input.Claim,node);
    }

    private string? GroupClaimGrant(string id,string claim,string node) =>
        ReadSnapshot(() => new GroupLinkRepository(Db).GroupClaimGrant(id, claim, node));

    internal GroupSession ClaimGroupCollaboration(string id,string claim,string node,bool withdraw=false) =>
        Atomic(() => new GroupLinkRepository(Db).ClaimGroupCollaboration(id, claim, node, withdraw));

    private GroupSession GroupStatus(GroupRosterRepository.GroupLink link,PeerGrant grant,string? token=null) =>
        ReadSnapshot(() => new GroupRosterRepository(Db).GroupStatus(link, grant, token));

    internal void DecideGroupCollaboration(string id,GroupSelection selection) =>
        Atomic(() => new GroupLinkRepository(Db).DecideGroupCollaboration(id, selection));

    private void StopGroupLink(string id,string status,bool remote=false) =>
        Atomic(() => new GroupLinkRepository(Db).StopGroupLink(id, status, remote));

    private GroupRosterRepository.GroupLink AuthorizeGroup(string id,string token,string node) =>
        ReadSnapshot(() => new GroupRosterRepository(Db).AuthorizeGroup(id, token, node));

    private bool SetRemoteGroup(GroupRosterRepository.GroupLink link,GroupRoster roster,string user,string status,PeerQuota? quota,bool upload,string? token,bool commandAuthorized) =>
        Atomic(() => new GroupLinkRepository(Db).SetRemoteGroup(link, roster, user, status, quota, upload, token, commandAuthorized));

    internal List<GroupView> GroupCollaborations() =>
        ReadSnapshot(() => new GroupRosterRepository(Db).GroupCollaborations());

    internal IEnumerable<GroupRouteMember> GroupRecipients(string topic,string? caller=null) =>
        ReadSnapshot(() => new GroupRosterRepository(Db).GroupRecipients(topic, caller).ToArray());
}
