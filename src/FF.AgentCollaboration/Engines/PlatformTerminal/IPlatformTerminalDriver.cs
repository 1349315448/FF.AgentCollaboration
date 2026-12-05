using System.Text.Json.Nodes;

namespace FF.AgentCollaboration.Engines;

internal interface IPlatformTerminalDriver : IDisposable
{
    const string PromptAccepted = "session/prompt_accepted";
    bool CanSteer => false;
    Action<string,JsonNode?> Notice { set; }
    Action<EngineErrorNotice>? ErrorNotice { set; }
    Func<JsonNode?,CancellationToken,Task<object>>? Permission { set; }
    Task<JsonNode> Request(string method,object parameters,CancellationToken ct);
    Task Notify(string method,object parameters,CancellationToken ct);
}
