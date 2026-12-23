namespace FF.AgentCollaboration.Domain;

internal sealed record VoiceAudit(string TraceId,string DeviceId,string Mode,string Scope,string ToolName,
    string? TargetTopicId,string? TargetRecipientId,string? ConfirmCardId,string Outcome,long DurationMs,string TimestampUtc,string? Reason=null);
