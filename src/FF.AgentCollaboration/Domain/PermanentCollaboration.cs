namespace FF.AgentCollaboration.Domain;

internal sealed record GroupMember(string Id, string Name, string Engine, bool Online,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Activity = null);
internal sealed record GroupRoster(string Topic, string Name, string Leader, GroupMember[] Members, bool Active, bool RepliesOnly=false);
internal sealed record GroupSelection(string[] Members, PeerDecision Policy, string? MemberMode = null, string? SuggestedMember = null, long? ExpiresAt = null,
    bool CommandAuthorized = false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? RestoreId { get; init; }
    internal static GroupSelection Client => new([],new PeerDecision("approve"),"client");
}
internal sealed record GroupShareInput(string Connection, GroupSelection Selection,string? Purpose=null);
internal sealed record GroupInvitation(string Id,string WindowId,string TopicId,string Purpose,string Connection,
    GroupSelection Selection,long? ExpiresAt);
internal sealed record GroupApplication(string Id, string Claim, string Purpose, GroupRoster Roster, string? SuggestedMember = null, bool FullGroup = false);
internal sealed record GroupSession(string Id, string Status, string Node, string User, GroupRoster Roster, PeerQuota? Quota,
    bool AllowUpload, string? Token = null, bool CommandAuthorized = false);
internal sealed record GroupView(string Id, string Topic, string Status, bool Requester, bool Connected, string User,
    GroupRoster Remote, string[] Members, PeerGrant Policy, PeerQuota? RemoteQuota, bool RemoteAllowsUpload, string Purpose,
    GroupRouteMember[] Recipients, string MemberMode, string? SuggestedMember, long? ExpiresAt, bool NeedsInvitation,
    GroupSelection? Proposal, string[] ConfiguredMembers, bool RemoteCommandAuthorized = false);
internal sealed record GroupRouteMember(string Key, string Link, string Window, string Name, string Topic, string User,
    string? Engine, bool Leader, bool Online, string? Activity = null);
internal sealed record GroupFileRef(string Id, string Name, bool Temporary=false);
internal sealed record GroupFileRoute(string Message,string? Sender,string? Recipient);
internal sealed record GroupPacket(string Id, string? Sender, string? Recipient, string Text, string? ReplyTo,
    bool ExpectsReply, bool? FinalReply, GroupFileRef[] Files,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? ReplyPolicy = null);
internal sealed record GroupReceipt(string Id, string Delivery, string? Work);
internal sealed record GroupExchange(GroupRoster? Roster, PeerQuota? Quota, bool AllowUpload, bool Revoke,
    GroupPacket? Message, string[] Track, GroupReceipt[] Receipts, bool CommandAuthorized = false);
internal sealed record GroupExchangeResult(GroupSession Session, GroupPacket? Message, string[] Track, GroupReceipt[] Receipts);
