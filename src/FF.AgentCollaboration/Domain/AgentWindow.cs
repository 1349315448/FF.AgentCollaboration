namespace FF.AgentCollaboration.Domain;

internal sealed record AgentWindow(string Id, string Name, string Engine, string Project, string? Model,
    string? Session, string? Effort, string? Mode, bool AutoReceive, bool Online, string TopicId)
{
    public string? TerminalMode { get; init; }
    internal bool IdleSleeping { get; init; }
    internal string? ActiveTerminalMode { get; init; }
    internal bool PlatformInbox => ActiveTerminalMode == "platform" || Engine == "dsh";
    public string? Role { get; init; }
    public bool IsLeader { get; init; }
    public bool DedicatedReadOnly { get; init; }
    public bool AutoStart { get; init; }
    public bool AutoBatch { get; init; } = true;
    public bool AllowPlatformUpdate { get; init; }
    public bool AllowSecretManage { get; init; }
    public bool AllowSecretAccess { get; init; }
    internal bool NewSessionPending { get; init; }
    internal bool LaunchModelPending { get; init; }
    public string? SessionTitle { get; init; }
    public string? SessionModel { get; init; }
    public string? Approval { get; init; }
    public string ReceiveMode { get; init; } = "queued";
    public bool SupportsImmediateReceive => EngineNames.SupportsImmediateReceive(Engine);
}
