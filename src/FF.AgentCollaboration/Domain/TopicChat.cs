namespace FF.AgentCollaboration.Domain;

internal sealed record VoiceRecipient(string Id,string Name,string TopicId,string Topic,string Project,string? Node,string Version);
internal sealed record ChatInput(string? Text, string[]? Targets, string[]? Files, bool RequestReply = false, string? HumanPeer = null, bool Temporary = false, string? RequestId = null,
    string? ReplyTo = null, string? ReuseFrom = null, string[]? AttachmentKeys = null, bool AnswerChoice = false, VoiceRecipient? VoiceTarget = null);
internal sealed record ChatDispatchInput(string RequestId,string[]? Targets,string? HumanPeer=null);
internal sealed record ChatForwardInput(string[]? Targets,string? HumanPeer,string? RequestId,string? Note=null);
internal sealed record ChatCancelSkip(string Id,string Target,string Reason);
internal sealed record ChatCancelResult(int CancelledCount,ChatCancelSkip[] Skipped,ChatReceipt[] Receipts,string? Error);
internal sealed record ChatForwardSource(string Id,string Text,string[] FileKeys,long? ExpiresAt);
internal sealed record TeamRoleEdit(string AgentId, string? Role);
internal sealed record ChatLink(string Id,string Name,string? LeaderId,string? LeaderName);
internal sealed record ChatLinkInput(string Group);
internal sealed record ChatLinkSelection(string Group,bool Enabled,string[]? Members,string[]? PeerMembers,string? MemberMode=null,string? PeerMode=null);
internal sealed record GroupPair(string First,string Second,string[] FirstMembers,string[] SecondMembers,string FirstMode,string SecondMode);
internal sealed record ChatReceipt(string Id, string Target, string Name, string Delivery, string? Work, bool Acknowledged,
    int RetryCount=0,string? StalledReason=null,string? DeliveredBy=null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ChatTraceSummary? Trace {get;init;}
}
internal sealed record ChatAttachment(string Name, string Key, string? Project = null, string? Path = null, long? ExpiresAt=null);
internal sealed record ChatPost(string Id, string Topic, string Source, string Sender, string Text, string CreatedAt,
    string? ReplyTo, ChatAttachment[] Attachments, ChatReceipt[] Receipts, long? PeerSeq = null, string? Kind = null,
    string? Application = null, string? ReplyTopic = null, string[]? Recipients = null,
    UpdateAuthorization[]? Authorizations = null, UserConfirmation? Confirmation = null,
    bool CanForward = false,string? ForwardedFrom = null);
internal sealed record UpdateAuthorization(string Id,string Post,string Window,string Name,string Action,string Version,string Mode,string Status,string? Operation)
{
    public bool Remembered { get; init; }
}
internal sealed record ChatUpload(string Name, Stream Content);

internal sealed record TopicChatQuery(string? Query, string? Sender, string? Before, int? Limit, string? TopicId, string? MessageId);
internal sealed record TopicChatPage(TopicChatRecord[] Messages, bool HasMore, string? NextBefore);
internal sealed record TopicChatRecord(string Id, string CreatedAt, string Sender, string Source, string[] Recipients, string Text,
    bool Truncated, TopicChatAttachment[] Attachments, TopicChatConfirmation? Confirmation);
internal sealed record TopicChatAttachment(string Name, string? Path, bool Expired);
internal sealed record TopicChatConfirmation(string Title, string? Kind, string Status, string? ResultSummary);
