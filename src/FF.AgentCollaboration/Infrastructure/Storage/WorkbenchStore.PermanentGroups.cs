using System.Security.Cryptography;
using System.Text.Json;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private sealed record GroupLink(string Id, string Topic, string Node, string InvitedWindow, string User,
        GroupRoster Remote, string RemoteStatus, string[] Members, PeerQuota? RemoteQuota, bool RemoteUpload,
        string? Endpoint, string? Pin, string? Share, string? Claim, string? Token, bool Connected, bool ReviewRequired,string MemberMode,string? SuggestedMember,long? ExpiresAt,
        GroupSelection? Proposal,bool RemoteCommandAuthorized);

    private static readonly JsonSerializerOptions GroupJson = new(JsonSerializerDefaults.Web);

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

    private const string GroupFields = """
        id,topic,peer_node,invited_window,peer_user,roster,peer_status,members,peer_quota,peer_upload,
        endpoint,pin,share,claim,token,seen>unixepoch()-12,review_required,member_mode,suggested_member,expires_at,proposal,peer_command_authorized
        """;

    private static GroupLink ReadGroup(Microsoft.Data.Sqlite.SqliteDataReader row) =>
        new(row.GetString(0),row.GetString(1),row.GetString(2),row.GetString(3),row.GetString(4),
            GroupDecode<GroupRoster>(row.GetString(5)),row.GetString(6),GroupDecode<string[]>(row.GetString(7)),
            row.IsDBNull(8)?null:GroupDecode<PeerQuota>(row.GetString(8)),row.GetBoolean(9),
            Optional(row,10),Optional(row,11),Optional(row,12),Optional(row,13),Optional(row,14),row.GetBoolean(15),row.GetBoolean(16),row.GetString(17),Optional(row,18),row.IsDBNull(19)?null:row.GetInt64(19),
            row.IsDBNull(20)?null:GroupDecode<GroupSelection>(row.GetString(20)),row.GetBoolean(21));

    private static string GroupEncode<T>(T value) => JsonSerializer.Serialize(value,GroupJson);
    private static T GroupDecode<T>(string value) => JsonSerializer.Deserialize<T>(value,GroupJson)!;
    private GroupLink Group(string id) => Read($"SELECT {GroupFields} FROM fed_group_link WHERE id=$p0",ReadGroup,WorkbenchInput.Id(id))
        .SingleOrDefault() ?? throw new FederationException(404,"unknown_group_link");

    private GroupRoster LocalGroupRoster(GroupLink link,PeerGrant grant,List<AgentWindow>? agents=null)
    {
        var topic = Topic(link.Topic, includeDeleted: true);
        string leader = topic.LeaderWindowId ?? grant.WindowId;
        bool client=link.MemberMode=="client";
        bool all=grant.CommandAuthorized || link.MemberMode=="all" || client;
        var members = (agents ?? Windows()).Where(window=>window.TopicId==topic.Id && (all || link.Members.Contains(window.Id)) && !window.DedicatedReadOnly)
            .Select(window=>new GroupMember(window.Id,window.Name,window.Engine,window.Online)).ToArray();
        bool active = topic.Status=="active" && topic.LeaderWindowId==grant.WindowId && grant.Status=="approved" && !grant.Paused && !link.ReviewRequired
            && (link.ExpiresAt==null || link.ExpiresAt>DateTimeOffset.UtcNow.ToUnixTimeSeconds()) && members.Length is >0 and <=50;
        return new(topic.Id,topic.Name,leader,members.Length<=50?members:[],active,client);
    }

    private string[] SelectGroupMembers(AgentWindow leader,string[] members,string? mode=null)
    {
        if (members is not { Length: <= 50 }) throw new WorkbenchError("请选择本组的协作成员，最多 50 位");
        if (mode=="all")
        {
            if (Windows().Count(w=>w.TopicId==leader.TopicId && !DedicatedReader(w.Id))>50)
                throw new WorkbenchError("单次合作最多 50 位成员，请指定参与成员");
            return [];
        }
        if (mode is not (null or "legacy" or "selected")) throw new WorkbenchError("参与范围无效");
        var chosen=members.Select(WorkbenchInput.Id);
        var ids=(mode=="selected"?chosen:chosen.Append(leader.Id)).Distinct().ToArray();
        if (ids.Length is 0 or >50) throw new WorkbenchError("请选择 1 至 50 位参与成员");
        foreach (string id in ids)
        {
            if (Window(id).TopicId!=leader.TopicId || DedicatedReader(id))
                throw new WorkbenchError("只能选择本组内可协作的 Agent",WorkbenchFailure.Forbidden);
        }
        return ids;
    }

    private static void CheckRemoteRoster(GroupRoster roster)
    {
        if (roster is null || roster.Members is not {Length:<=50} || roster.Members.Any(member=>member==null))
            throw new FederationException(400,"invalid_group_roster");
        WorkbenchInput.Id(roster.Topic);
        WorkbenchInput.Id(roster.Leader);
        WorkbenchInput.Text(roster.Name,"小组名称",100);
        if (roster.Members.Select(member=>WorkbenchInput.Id(member.Id)).Distinct().Count()!=roster.Members.Length)
            throw new FederationException(400,"invalid_group_roster");
        foreach(var member in roster.Members)
        {
            WorkbenchInput.AgentName(member.Name);
            WorkbenchInput.Text(member.Engine,"引擎",32);
        }
        if (roster.Active && roster.Members.Length==0)
            throw new FederationException(400,"invalid_group_roster");
    }

    internal string StartGroupCollaboration(string topic,string endpoint,string pin,string node,string window,string token,
        string purpose,GroupSelection selection,string? remoteTopic,string? previewName)
    {
        string id=Guid.NewGuid().ToString("N");
        string name=string.IsNullOrWhiteSpace(previewName)?"":WorkbenchInput.Text(previewName,"对方小组名称",100);
        Atomic(()=>{
            var leader=ExternalLeader(topic);
            if (node==FederationNode().NodeId) throw new WorkbenchError("请选择另一台工作台的小组",WorkbenchFailure.Conflict);
            if (selection.RestoreId is { } restore) RequireGroupRestore(restore,topic,node,window,pin,remoteTopic);
            var existing=Read("""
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
                Exec("""
                    UPDATE fed_group_link SET endpoint=$p1,share=CASE WHEN peer_status='applying' THEN $p2 ELSE share END,
                      seen=0 WHERE id=$p0
                    """,id,endpoint,token);
                return;
            }
            if (selection.RestoreId!=null) throw new WorkbenchError("原协作已失效",WorkbenchFailure.Conflict);
            if (selection.MemberMode=="client") selection=GroupSelection.Client with {SuggestedMember=selection.SuggestedMember};
            var members=SelectGroupMembers(leader,selection.Members,selection.MemberMode=="client"?"all":selection.MemberMode);
            CheckGroupDuplicate(topic,node,remoteTopic,window);
            CheckPeerPolicy(selection.Policy,"read_write");
            Exec("""
                INSERT INTO fed_grant(id,window_id,node,name,ip,purpose,status,claim_hash,kind)
                VALUES($p0,$p1,$p2,'','',$p3,'pending',$p4,'group')
                """,id,leader.Id,node,purpose,Hash(NewGrant()));
            SavePeerPolicy(id,selection.Policy);
            Exec("""
                INSERT INTO fed_group_link(id,topic,invited_window,peer_node,roster,peer_status,members,endpoint,pin,share,claim,member_mode,suggested_member,expires_at)
                VALUES($p0,$p1,$p2,$p3,$p4,'applying',$p5,$p6,$p7,$p8,$p9,$p10,$p11,$p12)
                """,id,topic,window,node,GroupEncode(new GroupRoster(remoteTopic??"",name,window,[],false)),GroupEncode(members),endpoint,pin,token,NewGrant(),selection.MemberMode??"legacy",
                selection.SuggestedMember==null?null:WorkbenchInput.Id(selection.SuggestedMember),selection.ExpiresAt);
            Mail(topic,"group-application",id,leader.Id,"我",purpose);
        });
        return id;
    }

    private void CheckGroupDuplicate(string topic,string node,string? remoteTopic,string window,string? except=null)
    {
        if (Read("""
            SELECT 1 FROM fed_group_link l JOIN fed_grant g ON g.id=l.id
            WHERE l.topic=$p0 AND l.peer_node=$p1 AND l.id IS NOT $p4 AND g.status IN ('pending','approved')
              AND l.peer_status NOT IN ('revoked','rejected') AND
              (($p2 IS NULL AND l.invited_window=$p3) OR json_extract(l.roster,'$.topic')=$p2)
            LIMIT 1
            """,r=>true,topic,node,remoteTopic,window,except).Any())
            throw new FederationException(409,"group_link_exists");
    }

    internal GroupSession ApplyGroupCollaboration(string share,string node,string user,string ip,GroupApplication input)
    {
        string id=WorkbenchInput.Id(input.Id);
        if (!FederationPolicy.IsSecret(input.Claim) || node==FederationNode().NodeId)
            throw new FederationException(403,"invalid_claim");
        string purpose=WorkbenchInput.Text(input.Purpose,"申请用途",300);
        CheckRemoteRoster(input.Roster);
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
                """,id,leader.TopicId,window,node,user,GroupEncode(CleanPeerActivity(input.Roster,false)),
                proposal==null&&input.SuggestedMember!=null?WorkbenchInput.Id(input.SuggestedMember):null,
                proposal?.MemberMode??(input.FullGroup && input.SuggestedMember==null?"all":"legacy"),proposal==null?null:GroupEncode(proposal));
            Mail(leader.TopicId,"group-application",id,window,user,
                $"{user} 的「{input.Roster.Name}」申请与「{Topic(leader.TopicId).Name}」合作。\n用途：{purpose}");
        });
        return ClaimGroupCollaboration(id,input.Claim,node);
    }

    private string? GroupClaimGrant(string id,string claim,string node)
    {
        var matches=Read("""
            SELECT g.salt FROM fed_grant g JOIN fed_group_link l ON l.id=g.id
            WHERE g.id=$p0 AND g.claim_hash=$p1 AND g.node=$p2 AND l.endpoint IS NULL
            """,r=>Optional(r,0),WorkbenchInput.Id(id),Hash(claim),node);
        if (matches.Count!=1) throw new FederationException(403,"invalid_claim");
        return matches[0];
    }

    internal GroupSession ClaimGroupCollaboration(string id,string claim,string node,bool withdraw=false)
    {
        GroupSession? result=null;
        Atomic(()=>{
            string? salt=GroupClaimGrant(id,claim,node);
            var grant=Grant(id);
            if (withdraw && grant.Status is "pending" or "approved")
            {
                StopGroupLink(id,"revoked");
                grant=Grant(id);
            }
            string? token=salt==null || grant.Status!="approved"?null:
                Convert.ToHexString(HMACSHA256.HashData(Convert.FromHexString(salt),Convert.FromHexString(claim)));
            if (token!=null) Exec("UPDATE fed_grant SET token_hash=$p1 WHERE id=$p0 AND token_hash IS NULL",id,Hash(token));
            var link=Group(id);
            result=GroupStatus(link,grant,token);
        });
        return result!;
    }

    private GroupSession GroupStatus(GroupLink link,PeerGrant grant,string? token=null)
    {
        var node=FederationNode();
        var roster=LocalGroupRoster(link,grant);
        if (grant.Status!="approved") roster=roster with { Members=[] };
        return new(link.Id,grant.Status,node.NodeId,node.NodeName!,roster,grant.Status=="approved"?PeerQuota.From(grant):null,
            grant.GroupAllowsUpload,token,grant.CommandAuthorized);
    }

    internal void DecideGroupCollaboration(string id,GroupSelection selection) => Atomic(()=>{
        if (selection.Policy==null) throw new WorkbenchError("请选择常驻协作权限");
        var link=Group(id);
        var grant=Grant(id);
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
                Exec("UPDATE fed_grant SET paused=$p1 WHERE id=$p0",id,selection.Policy.Paused);
                RecheckGroupInbox(link,Grant(id));
                return;
            }
            if (action!="open" || link.RemoteStatus!="approved" || selection.MemberMode is not ("all" or "selected"))
                throw new WorkbenchError("请明确选择要向对方开放的成员",WorkbenchFailure.Forbidden);
            action="configure";
        }
        if (action=="approve" && link.Proposal?.MemberMode=="selected" && selection.CommandAuthorized)
            throw new WorkbenchError("指定成员的邀请不能同时授权全组指挥",WorkbenchFailure.Forbidden);
        if (action=="approve" || action=="configure" && selection.ExpiresAt!=link.ExpiresAt)
            CheckCooperationDeadline(selection);
        if (action=="configure" && grant.Status=="approved" && selection.CommandAuthorized!=grant.CommandAuthorized)
        {
            if (selection.CommandAuthorized)
            {
                var currentLeader=ExternalLeader(link.Topic);
                if (link.ReviewRequired || currentLeader.Id!=grant.WindowId)
                    throw new WorkbenchError("请先重新确认该小组的协作权限",WorkbenchFailure.Conflict);
                SelectGroupMembers(currentLeader,[],"all");
            }
            // Switching the override never rewrites the policy it will fall back to.
            Exec("UPDATE fed_grant SET command_authorized=$p1 WHERE id=$p0",id,selection.CommandAuthorized);
            RecheckGroupInbox(link,Grant(id));
            return;
        }
        var leader=ExternalLeader(link.Topic);
        var members=SelectGroupMembers(leader,selection.Members,selection.MemberMode);
        if (selection.CommandAuthorized && selection.MemberMode!="all") SelectGroupMembers(leader,[],"all");
        if (!(action=="approve" && grant.Status=="pending" || action=="configure" && grant.Status=="approved"))
            throw new FederationException(409,"invalid_transition");
        if (action=="approve" && link.Proposal is {MemberMode:"selected"} proposal &&
            (selection.MemberMode!="selected" || members.Except(proposal.Members).Any()))
            throw new WorkbenchError("只能同意此链接已指定的成员",WorkbenchFailure.Forbidden);
        string permission = action=="approve" && link.Endpoint==null
            ? (Share(link.InvitedWindow)?.Permission ?? throw new FederationException(409,"sharing_disabled"))
            : "read_write";
        CheckPeerPolicy(selection.Policy,permission);
        if (selection.Policy.Paused || (grant.PermissionMode=="read_write" && selection.Policy.PermissionMode=="read_only"))
            WithdrawPeerInbox(id);
        Exec("UPDATE fed_group_link SET members=$p1,member_mode=$p2,expires_at=$p3,review_required=0 WHERE id=$p0",id,GroupEncode(members),selection.MemberMode??"legacy",selection.ExpiresAt);
        Exec("UPDATE fed_grant SET window_id=$p1 WHERE id=$p0",id,leader.Id);
        SavePeerPolicy(id,selection.Policy,selection.CommandAuthorized);
        RecheckGroupInbox(Group(id),Grant(id));
    });

    private void StopGroupLink(string id,string status,bool remote=false)
    {
        var grant=Grant(id);
        var link=Group(id);
        if(grant.Status=="approved" && status=="revoked" && link.RemoteStatus=="approved")
        {
            string group=link.Remote.Name;
            string text=remote?$"{link.User} 已解除「{group}」与你的小组协作。":$"已解除与「{group}」的小组协作。";
            Mail(link.Topic,"permission",id,InboxItem.ChatUser,remote?link.User:"协作平台",text);
        }
        WithdrawPeerInbox(id);
        Exec("UPDATE fed_grant SET status=$p1 WHERE id=$p0",id,status);
        Exec("UPDATE fed_group_mail SET delivery='blocked' WHERE link=$p0 AND incoming=0 AND delivery='pending'",id);
        Exec("DELETE FROM fed_send_file WHERE dispatch IN (SELECT id FROM fed_group_mail WHERE link=$p0 AND incoming=0)",id);
    }

    private GroupLink AuthorizeGroup(string id,string token,string node)
    {
        if (!Read("""
            SELECT 1 FROM fed_grant g JOIN fed_group_link l ON l.id=g.id
            WHERE g.id=$p0 AND g.token_hash=$p1 AND g.node=$p2 AND l.endpoint IS NULL
            """,r=>true,WorkbenchInput.Id(id),Hash(token),node).Any())
            throw new FederationException(403,"invalid_group_grant");
        return Group(id);
    }

    private bool SetRemoteGroup(GroupLink link,GroupRoster roster,string user,string status,PeerQuota? quota,bool upload,string? token,bool commandAuthorized)
    {
        CheckRemoteRoster(roster);
        if (link.Remote.Topic.Length>0 && link.Remote.Topic!=roster.Topic)
            throw new FederationException(409,"group_link_conflict");
        if (status=="approved" && link.RemoteStatus!="approved")
            CheckGroupDuplicate(link.Topic,link.Node,roster.Topic,link.InvitedWindow,link.Id);
        var packed=GroupEncode(CleanPeerActivity(roster,status=="approved"));
        bool change=Exec("""
            UPDATE fed_group_link SET peer_user=$p1,roster=$p2,peer_status=$p3,peer_quota=$p4,peer_upload=$p5,
              token=coalesce($p6,token),share=NULL,seen=unixepoch(),peer_command_authorized=$p7
            WHERE id=$p0 AND (peer_user!=$p1 OR roster!=$p2 OR peer_status!=$p3 OR peer_quota IS NOT $p4
               OR peer_upload!=$p5 OR ($p6 IS NOT NULL AND token IS NOT $p6) OR peer_command_authorized!=$p7 OR seen<=unixepoch()-12)
            """,link.Id,user,packed,status,quota==null?null:GroupEncode(quota),upload,token,commandAuthorized && status=="approved")>0;
        if (!change) Exec("UPDATE fed_group_link SET seen=unixepoch() WHERE id=$p0",link.Id);
        if (status is "revoked" or "rejected") StopGroupLink(link.Id,status,remote:true);
        else if (change) RecheckGroupInbox(Group(link.Id),Grant(link.Id));
        return change;
    }

    private static GroupRoster CleanPeerActivity(GroupRoster roster, bool approved) =>
        roster with { Members = roster.Members.Select(member => member with
        {
            Activity = PeerActivity.Normalize(approved && roster.Active && member.Online,member.Activity)
        }).ToArray() };

    internal List<GroupView> GroupCollaborations() =>
        Read($"SELECT {GroupFields} FROM fed_group_link WHERE topic IN (SELECT id FROM topics WHERE deleted_at IS NULL) ORDER BY rowid DESC",ReadGroup).Select(link=>{
            var grant=Grant(link.Id);
            string status=grant.Status=="approved" ? link.RemoteStatus : grant.Status;
            if (status=="approved" && (!LocalGroupRoster(link,grant).Active || !link.Remote.Active)) status="paused";
            var contacts=status=="approved"? GroupMembers(link).ToArray():[];
            bool needsInvitation=!link.Connected && status is ("approved" or "pending" or "applying" or "paused")
                && link.Endpoint?.StartsWith("rtc://", StringComparison.Ordinal)==true && Read("""
                    SELECT 1 FROM settings WHERE key='rtc_room.'||$p0 AND julianday(json_extract(value,'$.expiresAt'))<=julianday('now')
                    AND (json_extract(value,'$.resumeTicket') IS NULL OR coalesce(json_array_length(value,'$.bindings'),0)=0)
                    """,_=>true,link.Endpoint[6..]).Any();
            return new GroupView(link.Id,link.Topic,status,link.Endpoint!=null,link.Connected,link.User,link.Remote,LocalGroupRoster(link,grant).Members.Select(m=>m.Id).ToArray(),
                grant,link.RemoteQuota,link.RemoteUpload,grant.Purpose,contacts,link.MemberMode,link.SuggestedMember,link.ExpiresAt,needsInvitation,
                grant.Status=="pending"?link.Proposal:null,link.Members,link.RemoteCommandAuthorized);
        }).ToList();

    private static IEnumerable<GroupRouteMember> GroupMembers(GroupLink link) =>
        link.Remote.RepliesOnly ? [] : link.Remote.Members.Select(member=>GroupMemberTarget(link,member.Id)).Append(GroupMemberTarget(link,null));

    internal IEnumerable<GroupRouteMember> GroupRecipients(string topic,string? caller=null)
    {
        foreach(var link in Read($"SELECT {GroupFields} FROM fed_group_link WHERE topic=$p0 AND peer_status='approved'",ReadGroup,topic))
        {
            var local=LocalGroupRoster(link,Grant(link.Id));
            if (!local.Active || !link.Remote.Active || caller!=null && !local.Members.Any(member=>member.Id==caller)) continue;
            foreach(var member in GroupMembers(link)) yield return member;
        }
    }
}
