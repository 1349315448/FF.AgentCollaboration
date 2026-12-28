namespace FF.AgentCollaboration.Application;

internal sealed record CreateAgent(string? Name, string? Project, string? Engine, string? Model,
    string? Session, string? Effort, string? Mode, bool NewSession, string? Topic, bool ForkSession = false, string? Approval = null, string? Role = null, string? ReleasedWindow = null, string? TerminalMode = null);
internal sealed record TerminalInput(string? Text, string? MessageId, Domain.ManualEditorDraft? Draft = null, bool AutomaticDraft = false);
internal sealed record AgentConfiguration(string? Name, string? Role, string? Engine, string? SessionMode, string? SessionId,
    string? Model, string? Effort, string? Mode, string? Approval, bool UpdateModel = false, bool? AutoStart = null, bool? AllowPlatformUpdate = null, string? TerminalMode = null, bool RetryPlatform = false, bool? AutoBatch = null);
internal sealed record ChangeSession(bool NewSession, string? Session);
internal sealed record RequestHandoff(string? Note = null, string? Title = null, string? Summary = null);
internal sealed record HistoryAction(string? Session, bool Archived, string? Engine = null);
internal sealed record ChangeAutoReceive(bool? Enabled, string? Mode, bool? Batch = null);
internal sealed record FailedTurnRetryPreference(bool? Enabled);
internal sealed record OpenApproval(string Terminal);
internal sealed record ChangeApproval(string? Terminal, string Approval, bool Restart = false);
internal sealed record RenameAgent(string? Name);
internal sealed record SelectProject(string? Path, string? KnowledgeMode = null);

internal sealed record MentionTarget(string SourceTerminal, string TargetId, string? TargetTerminal = null);
