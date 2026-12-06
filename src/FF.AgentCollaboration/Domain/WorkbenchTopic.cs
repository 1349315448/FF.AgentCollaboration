namespace FF.AgentCollaboration.Domain;

internal sealed record WorkbenchTopic(string Id, string Name, string Project, string? Goal, string Status,
    string? Folder, string CreatedAt, string? FinishedAt, string? FinishSummary, string? LeaderWindowId = null)
{
    public string? Activity { get; init; }
    public int EnabledScheduleCount { get; init; }
}
internal sealed record ReleasedSession(string WindowId,string Name,string Engine,string Project,string Session,string Title,string Topic);
internal sealed record TopicInput(string? Name, string? Project, string? Goal, string? Folder);
