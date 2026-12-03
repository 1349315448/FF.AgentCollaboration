using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Engines;

internal sealed class StandardAcpDriver(RpcPipe pipe,string resume,bool canFork=false) : IPlatformTerminalDriver
{
    public Action<string,JsonNode?> Notice { set=>pipe.Notice=value; }
    public Func<JsonNode?,CancellationToken,Task<object>>? Permission { set=>pipe.Permission=value; }
    public Task Notify(string method,object parameters,CancellationToken ct) => pipe.Notify(method,parameters,ct);
    public void Dispose() => pipe.Dispose();

    internal static async Task<IPlatformTerminalDriver> Open(string engine,string cwd,string? session,CancellationToken ct)
    {
        if (engine=="dsh") return new StandardAcpDriver(await DeepSeekEngine.Connect(cwd,ct,session),"session/resume");
        string[] args=engine switch {
            "copilot" => ["--acp","--no-auto-update","--log-level","none"],
            "antigravity" or "opencode" => ["acp"],
            "qwen" or "codebuddy" or "qoder" => ["--acp"],
            _ => throw new WorkbenchError("当前引擎不提供 ACP v1")
        };
        var pipe=new RpcPipe(EngineExecutable.FindExecutable(engine),args,cwd,null);
        try
        {
            var hello=await pipe.Request("initialize",new {protocolVersion=1,clientCapabilities=new {},
                clientInfo=new {name="ff-workbench",version="1"}},ct);
            var caps=hello["agentCapabilities"];
            if ((int?)hello["protocolVersion"]!=1) throw new WorkbenchError("引擎 ACP 版本不兼容");
            string resume=caps?["sessionCapabilities"]?["resume"] is JsonObject ? "session/resume"
                : (bool?)caps?["loadSession"]==true ? "session/load" : throw new WorkbenchError("引擎未提供会话恢复");
            return new StandardAcpDriver(pipe,resume,caps?["sessionCapabilities"]?["fork"] is JsonObject);
        }
        catch { pipe.Dispose(); throw; }
    }

    public async Task<JsonNode> Request(string method,object parameters,CancellationToken ct)
    {
        if (method=="session/fork" && !canFork) throw new WorkbenchError("此版本仅在原生终端支持分叉会话");
        if (legacyModels is JsonArray legacy && method=="session/set_config_option" && JsonSerializer.SerializeToNode(parameters) is JsonObject opts && (string?)opts["configId"]=="model")
        {
            await pipe.Request("session/set_model",new {sessionId=(string?)opts["sessionId"], modelId=(string?)opts["value"]},ct);
            legacy[0]!["currentValue"]=opts["value"]?.DeepClone();
            return new JsonObject {["configOptions"]=legacy.DeepClone()};
        }
        if (method=="session/resume") method=resume;
        var result=await pipe.Request(method,parameters,ct);
        if (result["configOptions"]==null && result["models"] is JsonObject models && models["availableModels"] is JsonArray available)
        {
            var options=new JsonArray(available.Select(item=>(JsonNode?)new JsonObject {
                ["value"]=item?["modelId"]?.DeepClone(), ["name"]=item?["name"]?.DeepClone() }).ToArray());
            result["configOptions"]=new JsonArray(new JsonObject { ["id"]="model",["currentValue"]=models["currentModelId"]?.DeepClone(),["options"]=options });
            legacyModels=result["configOptions"]?.DeepClone();
        }
        return result;
    }
    private JsonNode? legacyModels;
}
