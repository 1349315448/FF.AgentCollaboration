using System.Text.Json.Nodes;

namespace FF.AgentCollaboration.Engines;

internal interface IPlatformTerminalDriver : IDisposable
{
    Action<string,JsonNode?> Notice { set; }
    Func<JsonNode?,CancellationToken,Task<object>>? Permission { set; }
    Task<JsonNode> Request(string method,object parameters,CancellationToken ct);
    Task Notify(string method,object parameters,CancellationToken ct);
}
