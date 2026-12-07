using System.Collections.Concurrent;

namespace FF.AgentCollaboration.Application;

internal sealed class WindowActivityReconciler(TimeProvider clock, Action changed)
{
    internal readonly record struct Observation(bool Online, string Activity, string? Phase, string? GrantHash, long LastActivity, bool HasInProgress = false);
    internal readonly record struct Appearance(string Activity, bool BackgroundWorking)
    {
        internal bool Active => Activity is "working" or "waiting" || BackgroundWorking;
    }

    private static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, byte> signaled = new();
    private readonly Dictionary<string, Appearance> active = new();
    private Dictionary<string, (string GrantHash, long ReportedAt)> tasks = new();
    private readonly object pluginLock = new();
    private readonly Dictionary<(string Window, string? GrantHash), (int Calls, long Timestamp)> plugins = new();

    internal void Signal(string window) => signaled.TryAdd(window, 0);

    // 只有运行代次或任务上报变化的窗口需要重新入队。
    internal void UpdateTasks(Dictionary<string, (string GrantHash, long ReportedAt)> next)
    {
        foreach (var (id, task) in next)
            if (tasks.GetValueOrDefault(id) != task) Signal(id);
        foreach (string id in tasks.Keys)
            if (!next.ContainsKey(id)) Signal(id);
        tasks = next;
    }

    internal Appearance View(string window, Observation observed, (string? GrantHash, long ReportedAt) task) =>
        Evaluate(window, observed, task).View;

    internal long LastPluginActivity(string window, string? grantHash)
    {
        lock (pluginLock) return plugins.GetValueOrDefault((window, grantHash)).Timestamp;
    }

    private (Appearance View, bool Active) Evaluate(string window, Observation observed, (string? GrantHash, long ReportedAt) task)
    {
        if (!observed.Online) return (new("offline", false), false);

        (int Calls, long Timestamp) plugin;
        lock (pluginLock) plugin = plugins.GetValueOrDefault((window, observed.GrantHash));
        bool busy = observed.Phase is "requesting" or "thinking" or "tool" or "working" || observed.HasInProgress || plugin.Calls > 0;
        if (observed.Activity != "idle")
        {
            var current = new Appearance(observed.Activity, false);
            return (current, current.Active || busy);
        }
        if (busy) return (new("working", false), true);

        long lastActivity = Math.Max(observed.LastActivity, plugin.Timestamp);
        bool recentTerminal = lastActivity != 0 && clock.GetElapsedTime(lastActivity) < IdleLimit;
        bool recentReport = clock.GetUtcNow().ToUnixTimeMilliseconds() - task.ReportedAt < IdleLimit.TotalMilliseconds;
        bool background = task.GrantHash != null && task.GrantHash == observed.GrantHash && (recentTerminal || recentReport);
        return (new("idle", background), background);
    }

    internal void Tick(Func<string, Observation> observe)
    {
        var candidates = active.Keys.ToHashSet();
        foreach (string id in signaled.Keys)
            if (signaled.TryRemove(id, out _)) candidates.Add(id);

        bool refresh = false;
        foreach (string id in candidates)
        {
            var (view, keep) = Evaluate(id, observe(id), tasks.GetValueOrDefault(id));
            if (keep)
            {
                refresh |= active.GetValueOrDefault(id) != view;
                active[id] = view;
            }
            else refresh |= active.Remove(id);
        }
        if (refresh) changed();
    }

    internal IDisposable BeginPlugin(string window, string grantHash)
    {
        var key = (window, grantHash);
        lock (pluginLock) plugins[key] = (plugins.GetValueOrDefault(key).Calls + 1, clock.GetTimestamp());
        Signal(window);
        changed();
        return new PluginCall(this, window, grantHash);
    }

    internal void ForgetPluginRun(string window, string? grantHash)
    {
        lock (pluginLock) plugins.Remove((window, grantHash));
        Signal(window);
    }

    private void EndPlugin(string window, string grantHash)
    {
        var key = (window, grantHash);
        lock (pluginLock)
        {
            if (!plugins.TryGetValue(key, out var run)) return;
            plugins[key] = (run.Calls - 1, clock.GetTimestamp());
        }
        Signal(window);
        changed();
    }

    private sealed class PluginCall(WindowActivityReconciler owner, string window, string grantHash) : IDisposable
    {
        private WindowActivityReconciler? lease = owner;
        public void Dispose() => Interlocked.Exchange(ref lease, null)?.EndPlugin(window, grantHash);
    }
}
