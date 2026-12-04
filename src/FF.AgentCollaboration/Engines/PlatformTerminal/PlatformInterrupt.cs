namespace FF.AgentCollaboration.Engines;

// One prompt owns both its ACP cancellation and any pending local permission question.
internal sealed class PlatformInterrupt(IPlatformTerminalDriver rpc,Func<string> session,Action pauseDisplay,CancellationTokenSource stop) : IDisposable
{
    private readonly object gate=new();
    private CancellationTokenSource? turn;
    private bool armed, submitted;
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
        lock (gate) { armed=false; submitted=false; turn=new(); return turn.Token; }
    }
    internal Task<T> Submit<T>(Func<Task<T>> send)
    {
        lock (gate)
        {
            var response=send();
            submitted=true;
            // A priority message can beat the prompt to the wire after the host sees "working".
            if (turn?.IsCancellationRequested==true) cancelWrite=SendCancel();
            return response;
        }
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
    internal void Prioritize(Action prepare)
    {
        lock (gate)
        {
            prepare();
            if (turn!=null) CancelTurn();
        }
    }
    private void CancelTurn()
    {
        if (turn==null || turn.IsCancellationRequested) return;
        pauseDisplay();
        Console.WriteLine("\x1b[33m已请求中断当前生成…\x1b[0m");
        if (submitted) cancelWrite=SendCancel();
        turn.Cancel();
    }
    private async Task SendCancel()
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try { await rpc.Notify("session/cancel",new {sessionId=session()},deadline.Token); }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or EngineRpcError)
        { Console.WriteLine("引擎未确认中断，可使用 /reconnect 重连。"); }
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
