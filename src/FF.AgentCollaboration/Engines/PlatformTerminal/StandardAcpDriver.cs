using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Engines;

internal sealed class StandardAcpDriver(RpcPipe pipe,string resume,string? fallbackResume=null,bool canFork=false) : IPlatformTerminalDriver
{
    public Action<EngineErrorNotice>? ErrorNotice { private get; set; }
    public Action<string,JsonNode?> Notice { set=>pipe.Notice=(method,data)=>{
        if (method=="session/update" && data?["update"] is JsonObject update &&
            (string?)update["sessionUpdate"]=="notice" && (string?)update["severity"]=="error" &&
            (string?)data["sessionId"]==activeSession)
        {
            string? title=EngineProtocolError.Field(update["title"]);
            string? description=EngineProtocolError.Field(update["description"]);
            ErrorNotice?.Invoke(new(new(string.Join("\n",new[]{title,description}.Where(text=>!string.IsNullOrWhiteSpace(text)))),false));
            return;
        }
        value(method,data);
    }; }
    private string? activeSession;
    public Func<JsonNode?,CancellationToken,Task<object>>? Permission { set=>pipe.Permission=value; }
    public Task Notify(string method,object parameters,CancellationToken ct) => pipe.Notify(method,parameters,ct);
    public void Dispose() => pipe.Dispose();

    private static RpcPipe OpenPipe(string engine,string cwd) =>
        new(EngineExecutable.FindExecutable(engine), engine switch {
            "copilot" => ["--acp","--no-auto-update","--log-level","none",
                "--allow-tool=ff_collab("+CollaborationTools.RequestUserConfirmation+")"],
            "antigravity" or "opencode" => ["acp"],
            MiniMaxEngine.Id => ["acp", "--no-ptc"],
            "codebuddy" => ["--acp","--allowedTools",CodeBuddyEngine.ConfirmationTool],
            "qwen" or "qoder" => ["--acp"],
            _ => throw new WorkbenchError("当前引擎不提供 ACP v1")
        },cwd,null);

    internal static object ClientCapabilities { get; } = new {session=new {notices=new {}}};

    private static Task<JsonNode> Initialize(RpcPipe pipe,CancellationToken ct) =>
        pipe.Request("initialize",new {protocolVersion=1,clientCapabilities=ClientCapabilities,
            clientInfo=new {name="ff-workbench",version="1"}},ct);

    internal static async Task<IPlatformTerminalDriver> Open(string engine,string cwd,string? session,CancellationToken ct)
    {
        if (engine=="dsh") return new StandardAcpDriver(await DeepSeekEngine.Connect(cwd,ct,session),"session/resume");
        var pipe=OpenPipe(engine,cwd);
        try
        {
            var hello=await Initialize(pipe,ct);
            var caps=hello["agentCapabilities"];
            if ((int?)hello["protocolVersion"]!=1) throw new WorkbenchError("引擎 ACP 版本不兼容");
            bool canLoad=(bool?)caps?["loadSession"]==true || caps?["sessionCapabilities"]?["load"] is JsonObject;
            bool canResume=caps?["sessionCapabilities"]?["resume"] is JsonObject;
            string resume=canLoad ? "session/load"
                : canResume ? "session/resume" : throw new WorkbenchError("引擎未提供会话恢复");
            return new StandardAcpDriver(pipe,resume,canLoad && canResume ? "session/resume" : null,caps?["sessionCapabilities"]?["fork"] is JsonObject);
        }
        catch { pipe.Dispose(); throw; }
    }

    public async Task<JsonNode> Request(string method,object parameters,CancellationToken ct)
    {
        if (method=="session/fork" && !canFork) throw new WorkbenchError("此版本仅在原生终端支持分叉会话");
        if (legacyModels is JsonArray legacy && method=="session/set_config_option" && JsonSerializer.SerializeToNode(parameters) is JsonObject opts && (string?)opts["configId"]=="model")
        {
            await pipe.Request("session/set_model",new {sessionId=(string?)opts["sessionId"], modelId=(string?)opts["value"]},ct);
            if (legacy.FirstOrDefault(o=>(string?)o?["id"]=="model" || (string?)o?["category"]=="model") is JsonObject modelNode)
                modelNode["currentValue"]=opts["value"]?.DeepClone();
            return new JsonObject {["configOptions"]=legacy.DeepClone()};
        }
        JsonNode result;
        if (method=="session/resume")
        {
            result=await ResumeWithRetry(parameters,ct);
        }
        else result=await pipe.Request(method,parameters,ct);
        if (method is "session/new" or "session/resume" or "session/fork")
            activeSession=EngineProtocolError.Field(result["sessionId"]) ??
                EngineProtocolError.Field(JsonSerializer.SerializeToNode(parameters)?["sessionId"]);
        var existingConfig=result["configOptions"] as JsonArray;
        bool hasModelConfig=existingConfig?.Any(o=>(string?)o?["id"]=="model" || (string?)o?["category"]=="model")==true;
        if (!hasModelConfig && result["models"] is JsonObject models && models["availableModels"] is JsonArray available && available.Count>0)
        {
            var options=new JsonArray(available.Select(item=>(JsonNode?)new JsonObject {
                ["value"]=item?["modelId"]?.DeepClone(), ["name"]=item?["name"]?.DeepClone() }).ToArray());
            var synthesized=new JsonObject { ["id"]="model",["category"]="model",["currentValue"]=models["currentModelId"]?.DeepClone(),["options"]=options };
            if (existingConfig==null)
            {
                existingConfig=new JsonArray(synthesized);
                result["configOptions"]=existingConfig;
            }
            else existingConfig.Add(synthesized);
            legacyModels=existingConfig.DeepClone();
        }
        return result;
    }

    private async Task<JsonNode> ResumeWithRetry(object parameters,CancellationToken ct)
    {
        string activeMethod=resume;
        for (int attempt=0;;attempt++)
        {
            try { return await pipe.Request(activeMethod,parameters,ct); }
            catch (EngineRpcError error) when (activeMethod==resume && fallbackResume!=null && error.Code==-32601)
            {
                activeMethod=fallbackResume;
                attempt=-1;
            }
            catch (EngineRpcError error) when (error.Code==-32023 && attempt<3)
            {
                // 引擎前序进程尚未释放会话写锁（如快速重启）时短暂退避重试。
                await Task.Delay(350 * (attempt + 1),ct);
            }
        }
    }
    private JsonNode? legacyModels;

    internal static async Task<IReadOnlyList<ModelChoice>> ListModels(string engine,string cwd,CancellationToken ct)
    {
        using var pipe=OpenPipe(engine,cwd);
        using var cancel=ct.Register(pipe.Abort);
        var hello=await Initialize(pipe,ct);
        var created=await pipe.Request("session/new",new {cwd,mcpServers=Array.Empty<object>()},ct);
        try
        {
            var config=created["configOptions"] as JsonArray;
            JsonNode? Find(string key) => config?.FirstOrDefault(o=>(string?)o?["id"]==key) ??
                config?.FirstOrDefault(o=>(string?)o?["category"]==(key=="reasoning_effort" ? "thought_level" : key));
            string[] efforts=FlattenOptions(Find("reasoning_effort")).Select(x=>x.Value).Distinct(StringComparer.Ordinal).ToArray();
            var modelOpt=Find("model");
            var list=new List<ModelChoice>();
            if (modelOpt!=null)
            {
                string? current=(string?)modelOpt["currentValue"];
                foreach (var (value,name) in FlattenOptions(modelOpt))
                    list.Add(new(value,name,value==current,efforts));
            }
            else if (created["models"] is JsonObject models && models["availableModels"] is JsonArray available)
            {
                string? current=(string?)models["currentModelId"];
                foreach (var item in available)
                    if ((string?)item?["modelId"] is { Length:>0 } id)
                        list.Add(new(id,(string?)item["name"]??id,id==current,efforts));
            }
            return list.DistinctBy(m=>m.Id,StringComparer.Ordinal).ToArray();
        }
        finally
        {
            if (hello["agentCapabilities"]?["sessionCapabilities"]?["close"] is JsonObject && (string?)created["sessionId"] is string sid)
            {
                using var close=new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await pipe.Request("session/close",new {sessionId=sid},close.Token); } catch { }
            }
        }
    }

    private static IEnumerable<(string Value,string Name)> FlattenOptions(JsonNode? option)
    {
        foreach (var item in option?["options"] as JsonArray ?? [])
        {
            if (item?["options"] is JsonArray children)
            {
                foreach (var child in children)
                    if ((string?)child?["value"] is { Length:>0 } v) yield return (v,(string?)child["name"]??v);
            }
            else if ((string?)item?["value"] is { Length:>0 } v) yield return (v,(string?)item["name"]??v);
        }
    }
}
