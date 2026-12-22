using System.Text.Json.Serialization;

namespace FF.AgentCollaboration.Domain;

internal sealed record ChatTraceSummary(bool Available,bool Live,bool SharedTurn,long ThoughtMs,int ToolCount,int FailedTools,bool HasAnswer,
    bool Running=false, DateTimeOffset? StartedAtUtc=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? LatestLine=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? LatestKind=null,
    DateTimeOffset? CompletedAtUtc=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? TurnKey=null);
internal sealed record ChatTraceTool(string Name,string Category,string Status,long? ElapsedMs);
internal sealed record ChatTraceDetail(ChatTraceSummary Summary,string? Reason,string? Thought,ChatTraceTool[] Tools,
    string? Answer,bool Truncated,Dictionary<string,int> ToolCounts);
internal sealed record TraceSnapshot(long ThoughtMs,Dictionary<string,int> Counts,int Failed,string? Answer,bool Truncated);
internal sealed record TraceRow(string Receipt,string Post,string Window,string Generation,long Turn,bool Shared,bool Hidden,
    bool Complete,bool HasAnswer,TraceSnapshot Snapshot);
