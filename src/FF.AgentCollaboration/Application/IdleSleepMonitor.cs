namespace FF.AgentCollaboration.Application;

internal sealed class IdleSleepMonitor(TimeProvider clock)
{
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);

    internal readonly record struct Window(string Id, string Generation, long LastActivity);

    private readonly Dictionary<string, (string Generation, long Since)> idle = new();
    private long? lastCheck;

    internal bool ShouldCheck()
    {
        long now = clock.GetTimestamp();
        if (lastCheck is long previous && clock.GetElapsedTime(previous, now) < CheckInterval) return false;
        lastCheck = now;
        return true;
    }

    internal string[] Due(int minutes, IEnumerable<Window> candidates)
    {
        if (minutes == 0)
        {
            idle.Clear();
            return [];
        }

        long now = clock.GetTimestamp();
        var observed = new HashSet<string>();
        var due = new List<string>();
        foreach (var window in candidates)
        {
            observed.Add(window.Id);
            if (!idle.TryGetValue(window.Id, out var tracked) || tracked.Generation != window.Generation)
                idle[window.Id] = (window.Generation, now);
            if (IsDue(window, minutes)) due.Add(window.Id);
        }
        foreach (string id in idle.Keys.Where(id => !observed.Contains(id)).ToArray()) idle.Remove(id);
        return [..due];
    }

    internal bool IsDue(Window window, int minutes) =>
        minutes > 0 && idle.TryGetValue(window.Id, out var tracked) && tracked.Generation == window.Generation &&
        clock.GetElapsedTime(Math.Max(tracked.Since, window.LastActivity)) >= TimeSpan.FromMinutes(minutes);

    internal void Forget(string id) => idle.Remove(id);
}
