using System.Security.Cryptography;
using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class GroupRosterRepository(StoreSession db)
{
    internal static GroupRouteMember GroupMemberTarget(GroupLink link,string? id)
    {
        var member=id==null?null:link.Remote.Members.FirstOrDefault(item=>item.Id==id)
            ?? throw new FederationException(403,"group_member_removed");
        return new(PeerMailRepository.ScopedContactId(link.Id,id??InboxItem.ChatUser),link.Id,id??InboxItem.ChatUser,
            member?.Name??link.User+" · 用户",link.Remote.Name,link.User,member?.Engine,id!=null && id==link.Remote.Leader,
            link.Connected && (member?.Online??true),link.Connected?member?.Activity:null);
    }

    internal sealed record GroupLink(string Id, string Topic, string Node, string InvitedWindow, string User,
        GroupRoster Remote, string RemoteStatus, string[] Members, PeerQuota? RemoteQuota, bool RemoteUpload,
        string? Endpoint, string? Pin, string? Share, string? Claim, string? Token, bool Connected, bool ReviewRequired,string MemberMode,string? SuggestedMember,long? ExpiresAt,
        GroupSelection? Proposal,bool RemoteCommandAuthorized);

    private static readonly JsonSerializerOptions GroupJson = new(JsonSerializerDefaults.Web);

    internal const string GroupFields = """
        id,topic,peer_node,invited_window,peer_user,roster,peer_status,members,peer_quota,peer_upload,
        endpoint,pin,share,claim,token,seen>unixepoch()-12,review_required,member_mode,suggested_member,expires_at,proposal,peer_command_authorized
        """;

    internal static GroupLink ReadGroup(Microsoft.Data.Sqlite.SqliteDataReader row) =>
        new(row.GetString(0),row.GetString(1),row.GetString(2),row.GetString(3),row.GetString(4),
            GroupDecode<GroupRoster>(row.GetString(5)),row.GetString(6),GroupDecode<string[]>(row.GetString(7)),
            row.IsDBNull(8)?null:GroupDecode<PeerQuota>(row.GetString(8)),row.GetBoolean(9),
            Optional(row,10),Optional(row,11),Optional(row,12),Optional(row,13),Optional(row,14),row.GetBoolean(15),row.GetBoolean(16),row.GetString(17),Optional(row,18),row.IsDBNull(19)?null:row.GetInt64(19),
            row.IsDBNull(20)?null:GroupDecode<GroupSelection>(row.GetString(20)),row.GetBoolean(21));

    internal static string GroupEncode<T>(T value) => JsonSerializer.Serialize(value,GroupJson);

    internal static T GroupDecode<T>(string value) => JsonSerializer.Deserialize<T>(value,GroupJson)!;

    internal GroupLink Group(string id) => db.Read($"SELECT {GroupFields} FROM fed_group_link WHERE id=$p0",ReadGroup,WorkbenchInput.Id(id))
        .SingleOrDefault() ?? throw new FederationException(404,"unknown_group_link");

    internal GroupRoster LocalGroupRoster(GroupLink link,PeerGrant grant,List<AgentWindow>? agents=null)
    {
        var topic = new TopicRepository(db).Topic(link.Topic, includeDeleted: true);
        string leader = topic.LeaderWindowId ?? grant.WindowId;
        bool client=link.MemberMode=="client";
        bool all=grant.CommandAuthorized || link.MemberMode=="all" || client;
        var members = (agents ?? new WindowRepository(db).Windows()).Where(window=>window.TopicId==topic.Id && (all || link.Members.Contains(window.Id)) && !window.DedicatedReadOnly)
            .Select(window=>new GroupMember(window.Id,window.Name,window.Engine,window.Online)).ToArray();
        bool active = topic.Status=="active" && topic.LeaderWindowId==grant.WindowId && grant.Status=="approved" && !grant.Paused && !link.ReviewRequired
            && (link.ExpiresAt==null || link.ExpiresAt>DateTimeOffset.UtcNow.ToUnixTimeSeconds()) && members.Length is >0 and <=50;
        return new(topic.Id,topic.Name,leader,members.Length<=50?members:[],active,client);
    }

    internal string[] SelectGroupMembers(AgentWindow leader,string[] members,string? mode=null)
    {
        if (members is not { Length: <= 50 }) throw new WorkbenchError("请选择本组的协作成员，最多 50 位");
        if (mode=="all")
        {
            if (new WindowRepository(db).Windows().Count(w=>w.TopicId==leader.TopicId && !new PeerAccessRepository(db).DedicatedReader(w.Id))>50)
                throw new WorkbenchError("单次合作最多 50 位成员，请指定参与成员");
            return [];
        }
        if (mode is not (null or "legacy" or "selected")) throw new WorkbenchError("参与范围无效");
        var chosen=members.Select(WorkbenchInput.Id);
        var ids=(mode=="selected"?chosen:chosen.Append(leader.Id)).Distinct().ToArray();
        if (ids.Length is 0 or >50) throw new WorkbenchError("请选择 1 至 50 位参与成员");
        foreach (string id in ids)
        {
            if (new WindowRepository(db).Window(id).TopicId!=leader.TopicId || new PeerAccessRepository(db).DedicatedReader(id))
                throw new WorkbenchError("只能选择本组内可协作的 Agent",WorkbenchFailure.Forbidden);
        }
        return ids;
    }

    internal static void CheckRemoteRoster(GroupRoster roster)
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

    internal GroupSession GroupStatus(GroupLink link,PeerGrant grant,string? token=null)
    {
        var node=new PeerAccessRepository(db).FederationNode();
        var roster=LocalGroupRoster(link,grant);
        if (grant.Status!="approved") roster=roster with { Members=[] };
        return new(link.Id,grant.Status,node.NodeId,node.NodeName!,roster,grant.Status=="approved"?PeerQuota.From(grant):null,
            grant.GroupAllowsUpload,token,grant.CommandAuthorized);
    }

    internal GroupLink AuthorizeGroup(string id,string token,string node)
    {
        if (!db.Read("""
            SELECT 1 FROM fed_grant g JOIN fed_group_link l ON l.id=g.id
            WHERE g.id=$p0 AND g.token_hash=$p1 AND g.node=$p2 AND l.endpoint IS NULL
            """,r=>true,WorkbenchInput.Id(id),WindowRepository.Hash(token),node).Any())
            throw new FederationException(403,"invalid_group_grant");
        return Group(id);
    }

    internal List<GroupView> GroupCollaborations() =>
        db.Read($"SELECT {GroupFields} FROM fed_group_link WHERE topic IN (SELECT id FROM topics WHERE deleted_at IS NULL) ORDER BY rowid DESC",ReadGroup).Select(link=>{
            var grant=new PeerAccessRepository(db).Grant(link.Id);
            string status=grant.Status=="approved" ? link.RemoteStatus : grant.Status;
            if (status=="approved" && (!LocalGroupRoster(link,grant).Active || !link.Remote.Active)) status="paused";
            var contacts=status=="approved"? GroupMembers(link).ToArray():[];
            bool needsInvitation=!link.Connected && status is ("approved" or "pending" or "applying" or "paused")
                && link.Endpoint?.StartsWith("rtc://", StringComparison.Ordinal)==true && db.Read("""
                    SELECT 1 FROM settings WHERE key='rtc_room.'||$p0 AND julianday(json_extract(value,'$.expiresAt'))<=julianday('now')
                    AND (json_extract(value,'$.resumeTicket') IS NULL OR coalesce(json_array_length(value,'$.bindings'),0)=0)
                    """,_=>true,link.Endpoint[6..]).Any();
            return new GroupView(link.Id,link.Topic,status,link.Endpoint!=null,link.Connected,link.User,link.Remote,LocalGroupRoster(link,grant).Members.Select(m=>m.Id).ToArray(),
                grant,link.RemoteQuota,link.RemoteUpload,grant.Purpose,contacts,link.MemberMode,link.SuggestedMember,link.ExpiresAt,needsInvitation,
                grant.Status=="pending"?link.Proposal:null,link.Members,link.RemoteCommandAuthorized);
        }).ToList();

    internal static IEnumerable<GroupRouteMember> GroupMembers(GroupLink link) =>
        link.Remote.RepliesOnly ? [] : link.Remote.Members.Select(member=>GroupMemberTarget(link,member.Id)).Append(GroupMemberTarget(link,null));

    internal IEnumerable<GroupRouteMember> GroupRecipients(string topic,string? caller=null)
    {
        foreach(var link in db.Read($"SELECT {GroupFields} FROM fed_group_link WHERE topic=$p0 AND peer_status='approved'",ReadGroup,topic))
        {
            var local=LocalGroupRoster(link,new PeerAccessRepository(db).Grant(link.Id));
            if (!local.Active || !link.Remote.Active || caller!=null && !local.Members.Any(member=>member.Id==caller)) continue;
            foreach(var member in GroupMembers(link)) yield return member;
        }
    }

    internal bool GroupTerminalAllowed(InboxItem item)
    {
        var link=db.Read("""
            SELECT m.link,m.sender FROM fed_group_mail m WHERE m.inbox=$p0 AND m.incoming=1
            """,r=>(Id:r.GetString(0),Sender:Optional(r,1)),item.Id).SingleOrDefault();
        if (link.Id==null) return true;
        var binding=Group(link.Id);
        var roster=LocalGroupRoster(binding,new PeerAccessRepository(db).Grant(binding.Id));
        return GroupTerminalAllowed(item,link.Sender,binding,roster);
    }

    internal static bool GroupTerminalAllowed(InboxItem item,string? sender,GroupLink binding,GroupRoster roster)
    {
        return roster.Active && binding.Remote.Active && binding.RemoteStatus=="approved" &&
            roster.Members.Any(member=>member.Id==item.Target) &&
            (sender==null || binding.Remote.Members.Any(member=>member.Id==sender));
    }
}
