using System.Text.Json.Nodes;

namespace FF.AgentCollaboration.Engines;

// The PTY, keyboard and inbox stay alive when a second harness has successfully loaded a new session.
internal sealed class PlatformConnection(IPlatformTerminalDriver initial) : IPlatformTerminalDriver
{
    private IPlatformTerminalDriver active=initial;
    private Action<string,JsonNode?> notice=(_,_)=>{};
    private Func<JsonNode?,CancellationToken,Task<object>>? permission;
    public Action<string,JsonNode?> Notice { set { notice=value; active.Notice=value; } }
    public Func<JsonNode?,CancellationToken,Task<object>>? Permission { set { permission=value; active.Permission=value; } }
    internal void Replace(IPlatformTerminalDriver next)
    {
        next.Notice=notice;
        next.Permission=permission;
        var previous=active;
        active=next;
        previous.Dispose();
    }
    public Task<JsonNode> Request(string method,object parameters,CancellationToken ct) => active.Request(method,parameters,ct);
    public Task Notify(string method,object parameters,CancellationToken ct) => active.Notify(method,parameters,ct);
    public void Dispose() => active.Dispose();
}
