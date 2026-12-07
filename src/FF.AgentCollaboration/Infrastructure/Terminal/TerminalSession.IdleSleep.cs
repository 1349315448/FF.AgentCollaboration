namespace FF.AgentCollaboration.Infrastructure.Terminal;

internal sealed partial class TerminalSession
{
    private bool sleepReserved;
    private long lastDeliveryActivity;

    internal long LastSleepActivity =>
        Math.Max(LastViewActivity, Math.Max(Volatile.Read(ref lastDeliveryActivity), Volatile.Read(ref lastKeyboardInput)));

    internal bool CanSleep
    {
        get
        {
            lock (outputLock)
                return Online && KeyboardWait <= TimeSpan.Zero &&
                    !manualTextPending && !draftMayContainText && deferredDraft == null &&
                    composingViewers.Count == 0 && mentionPickers.Count == 0 &&
                    !NativeApprovalVisible && !screens.Values.Any(screen => screen.Revision == revision && screen.Screen == "draft") &&
                    PlatformStatus?.PendingApproval == null;
        }
    }

    internal bool WithIdleSleepInputGuard(Func<bool> suspend)
    {
        if (!deliveryLock.Wait(0)) return false;
        try
        {
            if (!inputLock.Wait(0)) return false;
            try { return CanSleep && suspend(); }
            finally { inputLock.Release(); }
        }
        finally { deliveryLock.Release(); }
    }

    internal bool TryReserveIdleSleep(Func<bool> stillIdle)
    {
        lock (outputLock)
        {
            if (!stillIdle()) return false;
            sleepReserved = true;
            return true;
        }
    }

    internal void CancelIdleSleep()
    {
        lock (outputLock) sleepReserved = false;
    }
}
