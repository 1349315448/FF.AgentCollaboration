namespace FF.AgentCollaboration.Domain;

internal sealed record TopicCacheEntry(string Id, string Owner, string Identity, string? Seal);
internal sealed record CacheStamp(string Identity, long Bytes, DateTime ModifiedUtc, long Change)
{
    internal string Seal => FormattableString.Invariant($"{Identity}:{Bytes}:{ModifiedUtc.Ticks}:{Change}");
}
