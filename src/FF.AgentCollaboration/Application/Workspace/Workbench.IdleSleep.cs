using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Infrastructure.Terminal;
using Microsoft.Extensions.Logging;

namespace FF.AgentCollaboration.Application;

internal sealed partial class Workbench
{
    private readonly IdleSleepMonitor idleSleep = new(TimeProvider.System);

    private IdleSleepMonitor.Window? ObserveIdleSleep(string id, TerminalSession terminal)
    {
        if (!terminal.CanSleep || backingUpSessions.ContainsKey(id)) return null;
        var (online, _, activity) = terminal.ViewState();
        var observed = WindowRuntimeQuery.ObserveActivity(terminal, online, activity);
        if (!observed.Online || observed.Phase != null || events.WindowActivity.View(id, observed, default).Activity != "idle")
            return null;
        long lastActivity = Math.Max(terminal.LastSleepActivity, events.WindowActivity.LastPluginActivity(id, terminal.GrantHash));
        return new(id, terminal.Generation, lastActivity);
    }

    private async Task SleepIdleWindows(WorkbenchStore state, CancellationToken ct)
    {
        if (!idleSleep.ShouldCheck()) return;
        int minutes = state.IdleSleepMinutes();
        var candidates = new List<IdleSleepMonitor.Window>();
        if (minutes > 0)
            foreach (string id in state.IdleSleepCandidates())
                if (terminals.TryGetValue(id, out var terminal) && ObserveIdleSleep(id, terminal) is { } observed)
                    candidates.Add(observed);

        foreach (string id in idleSleep.Due(minutes, candidates))
        {
            await lifecycle.WaitAsync(ct);
            try
            {
                if (!terminals.TryGetValue(id, out var terminal) || terminal.GrantHash is not { } grant) continue;
                var window = state.Window(id);
                bool suspended = secretMcps.TrySuspendWindow(() => terminal.WithIdleSleepInputGuard(() =>
                {
                    window = TrackCopilotSession(state, window, terminal);
                    try
                    {
                        // Scheduled delivery can read terminal state inside its SQLite transaction.
                        return state.TrySuspendIdleWindow(id, grant, minutes, () => terminal.TryReserveIdleSleep(() =>
                            ObserveIdleSleep(id, terminal) is { } current && idleSleep.IsDue(current, minutes)));
                    }
                    catch
                    {
                        terminal.CancelIdleSleep();
                        throw;
                    }
                }));
                // A window that became ineligible since the scan must earn a new idle interval.
                idleSleep.Forget(id);
                if (!suspended) continue;
                try
                {
                    await DisposeTerminal(id);
                    RememberUnusedQwen(state, window, terminal);
                }
                catch (Exception error) when (error is WorkbenchError or System.ComponentModel.Win32Exception or IOException)
                {
                    logger.LogWarning(error, "Could not finish suspending terminal {WindowId}", id);
                }
                finally { events.Changed(); }
            }
            finally { lifecycle.Release(); }
        }
    }
}
