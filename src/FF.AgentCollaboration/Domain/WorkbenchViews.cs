namespace FF.AgentCollaboration.Domain;

internal sealed record PlatformApproval(string Id,string Tool,string Detail,bool CanAllowAlways,bool RequiresExplicitConsent);
internal sealed record PlatformOptionChoice(string Value,string Name,string? Group=null);
internal sealed record PlatformTerminalOptions(string? CurrentModel,PlatformOptionChoice[] Models,string? CurrentEffort,PlatformOptionChoice[] Efforts,string Approval);
internal sealed record PlatformTerminalStatus(string? Phase, string? Detail, int ToolCount, long Used, long Size,
    PlatformApproval? PendingApproval=null,bool CanSteer=false,bool HasModelOptions=false,bool HasEffortOptions=false);
internal sealed record WindowView(AgentWindow Agent, string? Terminal, uint? ExitCode, bool InputReady, string Activity, IReadOnlyList<InboxItem> Inbox, string? WakeError = null, bool McpRestartRequired = false, bool NativeInbox = false, string? Continuation = null, long? WorkingMs = null, string? WorkingSince = null, string? EffectiveTerminalMode = null, string? TerminalFallbackReason = null, PlatformTerminalStatus? PlatformStatus = null, string? DeliveryWait = null, bool CanMergeBatch = false, bool BackgroundWorking = false, bool IdleSleeping = false, string? ContinuationWait = null);
internal sealed record TimelineEntry(string Id, string Source, string Target, string From, string To, string Summary, string State, string? CreatedAt, bool Acknowledged, bool HasDocument, string? WorkState);
internal sealed record HandoffRoute(string Id, string Source, string Target, string State, bool Acknowledged,
    string? SourceTopic, string? TargetTopic, string? Post);
internal sealed record WorkbenchAlert(string Id,string Kind,string Project,string TopicId,string TopicName,
    string Sender,string Title,string MessageId,string CreatedAt);
internal sealed record WorkbenchView(string? Project, IReadOnlyList<string> Projects, IReadOnlyList<WorkbenchTopic> Topics, IReadOnlyList<WindowView> Windows,
    string? TimelineTopic, IReadOnlyList<TimelineEntry> Timeline, string MentionShortcut, IReadOnlyList<HandoffRoute> RecentHandoffs,
    FederationSummary Federation, IReadOnlyDictionary<string, string> KnowledgeModes,
    IReadOnlyList<TeamProposal> TeamProposals, IReadOnlyList<GroupPair> GroupLinks, string Version,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<WorkbenchAlert>? Alerts=null);
