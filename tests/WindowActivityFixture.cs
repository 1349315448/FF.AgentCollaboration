using FF.AgentCollaboration.Application;
using Observation = FF.AgentCollaboration.Application.WindowActivityReconciler.Observation;

var clock = new ManualClock();
int refreshes = 0;
var reconciler = new WindowActivityReconciler(clock, () => refreshes++);
var idle = new Observation(true, "idle", null, "current-grant", 0);
var current = idle;
var probes = new List<string>();
Observation Observe(string window)
{
    probes.Add(window);
    return window == "target" ? current : idle;
}
void Tick(params string[] expected)
{
    probes.Clear();
    reconciler.Tick(Observe);
    Check(probes.Order().SequenceEqual(expected.Order()), "unexpected sampled windows: " + string.Join(",", probes));
}
void Check(bool condition, string reason)
{
    if (!condition) throw new InvalidOperationException(reason);
}

Tick();
reconciler.Signal("idle-window");
Tick("idle-window");
Tick();
Check(refreshes == 0, "idle windows must not refresh the page");

foreach (string phase in new[] { "requesting", "thinking", "tool", "working" })
{
    current = idle with { Phase = phase };
    reconciler.Signal("target");
    Tick("target");
    Tick("target");
    Check(reconciler.View("target", current, default).Activity == "working", phase + " did not correct idle");
    current = idle;
    Tick("target");
    Tick();
}
current = idle with { Activity = "waiting", Phase = "tool" };
reconciler.Signal("target");
Tick("target");
Check(reconciler.View("target", current, default).Activity == "waiting", "waiting was overwritten");
int beforeOffline = refreshes;
current = current with { Online = false };
Tick("target");
Tick();
Check(refreshes == beforeOffline + 1, "physical exit did not refresh immediately");
Check(reconciler.View("target", current, default).Activity == "offline", "dead terminal retained stale status");
current = idle with { Phase = "disconnected" };
reconciler.Signal("target");
Tick("target");
Tick();
Check(reconciler.View("target", current, default).Activity == "idle", "recoverable engine disconnect is not a physical exit");

current = idle;
long recent = clock.GetUtcNow().ToUnixTimeMilliseconds();
reconciler.UpdateTasks(new() { ["target"] = ("old-grant", recent) });
Tick("target");
Tick();
reconciler.UpdateTasks(new() { ["target"] = ("current-grant", recent) });
Tick("target");
clock.Advance(TimeSpan.FromMilliseconds(119_999));
Tick("target");
Check(reconciler.View("target", idle, ("current-grant", recent)).BackgroundWorking, "background work expired before two minutes");
int beforeDecay = refreshes;
clock.Advance(TimeSpan.FromMilliseconds(1));
Tick("target");
Tick();
Check(refreshes == beforeDecay + 1, "background decay must refresh once and leave the set");
Check(!reconciler.View("target", idle, ("current-grant", recent)).BackgroundWorking, "quiet task retained display flag");

long resumed = clock.GetUtcNow().ToUnixTimeMilliseconds();
reconciler.UpdateTasks(new() { ["target"] = ("current-grant", resumed) });
Tick("target");
Check(reconciler.View("target", idle, ("current-grant", resumed)).BackgroundWorking, "new working report did not restore background work");
clock.Advance(TimeSpan.FromMinutes(1));
current = idle with { LastActivity = clock.GetTimestamp() };
clock.Advance(TimeSpan.FromMinutes(1));
Tick("target");
Check(reconciler.View("target", current, ("current-grant", resumed)).BackgroundWorking, "real terminal activity did not reset the quiet interval");
reconciler.UpdateTasks(new());
Tick("target");
Tick();

current = idle;
using var old = reconciler.BeginPlugin("target", "old-grant");
Tick("target");
Tick();
Check(reconciler.View("target", current, default).Activity == "idle", "plugin from the previous terminal turned the new one busy");
using var first = reconciler.BeginPlugin("target", "current-grant");
using var second = reconciler.BeginPlugin("target", "current-grant");
Tick("target");
clock.Advance(TimeSpan.FromMinutes(3));
first.Dispose();
Tick("target");
Check(reconciler.View("target", current, default).Activity == "working", "finishing one plugin call cleared overlapping work");
second.Dispose();
Tick("target");
Tick();
Check(reconciler.View("target", current, default).Activity == "idle", "completed plugin calls kept the window active");
Check(reconciler.View("target", current, ("current-grant", resumed)).BackgroundWorking, "plugin completion did not reset the quiet interval");
reconciler.ForgetPluginRun("target", "current-grant");
Tick("target");
Tick();
Check(!reconciler.View("target", current, ("current-grant", resumed)).BackgroundWorking, "retired run still contributed activity");
Console.WriteLine("PASS active-only sampling, two-way correction, quiet decay, task refresh, and overlapping plugin calls");

internal sealed class ManualClock : TimeProvider
{
    private static readonly DateTimeOffset Start = new(2026, 12, 7, 0, 0, 0, TimeSpan.Zero);
    private long ticks = 1;
    public override DateTimeOffset GetUtcNow() => Start.AddTicks(ticks);
    public override long GetTimestamp() => ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    internal void Advance(TimeSpan duration) => ticks += duration.Ticks;
}
