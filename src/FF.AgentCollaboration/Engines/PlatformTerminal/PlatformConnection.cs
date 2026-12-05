using System.Text.Json.Nodes;

namespace FF.AgentCollaboration.Engines;

// The PTY, keyboard and inbox stay alive when a second harness has successfully loaded a new session.
internal sealed class PlatformConnection(IPlatformTerminalDriver initial) : IPlatformTerminalDriver
{
    private IPlatformTerminalDriver? active=initial;
    private Action<string,JsonNode?> notice=(_,_)=>{};
    private Action<EngineErrorNotice>? errorNotice;
    private Func<JsonNode?,CancellationToken,Task<object>>? permission;
    public Action<string,JsonNode?> Notice { set { notice=value; if (active!=null) active.Notice=value; } }
    public Action<EngineErrorNotice>? ErrorNotice { set { errorNotice=value; if (active!=null) active.ErrorNotice=value; } }
    public Func<JsonNode?,CancellationToken,Task<object>>? Permission { set { permission=value; if (active!=null) active.Permission=value; } }
    public bool CanSteer => Volatile.Read(ref active)?.CanSteer==true;
    internal bool Connected => Volatile.Read(ref active)!=null;
    internal void Replace(IPlatformTerminalDriver next)
    {
        next.Notice=notice;
        next.ErrorNotice=errorNotice;
        next.Permission=permission;
        Interlocked.Exchange(ref active,next)?.Dispose();
    }
    private IPlatformTerminalDriver Active => Volatile.Read(ref active) ?? throw new IOException("平台会话已断开");
    public Task<JsonNode> Request(string method,object parameters,CancellationToken ct) => Active.Request(method,parameters,ct);
    public Task Notify(string method,object parameters,CancellationToken ct) => Active.Notify(method,parameters,ct);
    internal void Disconnect() => Interlocked.Exchange(ref active,null)?.Dispose();
    public void Dispose() => Disconnect();
}
