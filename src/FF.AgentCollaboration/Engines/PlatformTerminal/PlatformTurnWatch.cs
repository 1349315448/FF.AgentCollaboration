using System.Diagnostics;

namespace FF.AgentCollaboration.Engines;

internal sealed class PlatformTurnWatch(Action<string?> stalled) : IDisposable
{
    private static TimeSpan TimeoutFor(string name,int seconds) =>
        int.TryParse(Environment.GetEnvironmentVariable(name),out int ms)
            ? TimeSpan.FromMilliseconds(Math.Clamp(ms,100,600_000))
            : TimeSpan.FromSeconds(seconds);

    private readonly TimeSpan first=TimeoutFor("FF_PLATFORM_FIRST_BYTE_TIMEOUT_MS",180);
    private readonly TimeSpan idle=TimeoutFor("FF_PLATFORM_IDLE_TIMEOUT_MS",180);
    private readonly object gate=new();
    private Timer? timer;
    private long last;
    private bool sawEvent, paused, reported;

    internal void Start()
    {
        lock (gate)
        {
            last=Stopwatch.GetTimestamp();
            sawEvent=paused=reported=false;
            timer??=new Timer(_=>Check(),null,100,100);
        }
    }

    internal void Touch()
    {
        lock (gate)
        {
            if (last==0) return;
            last=Stopwatch.GetTimestamp();
            sawEvent=true;
            if (reported) { reported=false; stalled(null); }
        }
    }

    internal void Pause(bool value)
    {
        lock (gate)
        {
            Touch();
            paused=value;
        }
    }

    private void Check()
    {
        lock (gate)
        {
            if (last==0 || paused || reported) return;
            var limit=sawEvent?idle:first;
            if (Stopwatch.GetElapsedTime(last)<limit) return;
            reported=true;
            stalled((sawEvent?"模型输出已静默":"等待模型响应超时")+$"（{limit.TotalSeconds:0.#} 秒）");
        }
    }

    internal void Stop()
    {
        lock (gate)
        {
            last=0;
            if (reported) { reported=false; stalled(null); }
            timer?.Dispose();
            timer=null;
        }
    }

    public void Dispose()=>Stop();
}
