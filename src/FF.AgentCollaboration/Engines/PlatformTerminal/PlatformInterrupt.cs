namespace FF.AgentCollaboration.Engines;

// One prompt owns both its ACP cancellation and any pending local permission question.
internal sealed class PlatformInterrupt(IPlatformTerminalDriver rpc,Func<string> session,CancellationTokenSource stop) : IDisposable
{
    private readonly object gate=new();
    private CancellationTokenSource? turn;
    private bool armed;
    private Task cancelWrite=Task.CompletedTask;

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool SetConsoleCtrlHandler(nint handler,bool add);
    internal void Listen()
    {
        Console.CancelKeyPress+=OnKey;
        // A Windows launcher can pass down its ignore-Ctrl+C flag even in a new console.
        if (OperatingSystem.IsWindows()) SetConsoleCtrlHandler(0,false);
    }
    internal void InputReceived() { lock (gate) armed=false; }
    internal CancellationToken Begin()
    {
        lock (gate) { armed=false; turn=new(); return turn.Token; }
    }
    internal async Task Finish()
    {
        Task pending;
        lock (gate) { pending=cancelWrite; turn?.Dispose(); turn=null; }
        await pending;
    }
    internal void Escape()
    {
        lock (gate) { if (turn!=null) CancelTurn(); }
    }
    private void CancelTurn()
    {
        if (turn==null || turn.IsCancellationRequested) return;
        Console.WriteLine("\n\x1b[33m已请求中断当前生成…\x1b[0m");
        cancelWrite=rpc.Notify("session/cancel",new {sessionId=session()},stop.Token);
        turn.Cancel();
    }
    private void OnKey(object? sender,ConsoleCancelEventArgs args)
    {
        args.Cancel=true;
        lock (gate)
        {
            if (turn!=null)
            {
                CancelTurn();
            }
            else if (armed) stop.Cancel();
            else { armed=true; Console.WriteLine("\n再按一次 Ctrl+C 或输入 /exit 退出。"); }
        }
    }
    public void Dispose()
    {
        Console.CancelKeyPress-=OnKey;
        lock (gate) { turn?.Dispose(); turn=null; }
    }
}
