using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Engines;

internal sealed class CodexRpcDriver(RpcPipe pipe,string cwd,bool supportsSteer) : IPlatformTerminalDriver
{
    private string? session,turn,model,effort,finished;
    private bool cancelling;
    private volatile bool steerAvailable;
    private volatile bool steerUnsupported;
    private readonly object steerGate=new();
    private Task<JsonNode>? pendingSteer;
    public bool CanSteer => supportsSteer && steerAvailable && !steerUnsupported;
    private List<(string Method,JsonNode? Data)>? beforeTurnAck;
    private string? approvalPolicy;
    private JsonArray models=[];
    public Action<string,JsonNode?> Notice {private get;set;}=(_,_)=>{};
    public Func<JsonNode?,CancellationToken,Task<object>>? Permission {private get;set;}
    private static string[] overrides=[];
    internal static void TakeLaunchOptions()
    {
        var value=Environment.GetEnvironmentVariable("FF_PLATFORM_RPC_ARGS");
        Environment.SetEnvironmentVariable("FF_PLATFORM_RPC_ARGS",null);
        overrides=value==null ? [] : JsonSerializer.Deserialize<string[]>(value) ?? [];
    }
    internal static async Task<IPlatformTerminalDriver> Open(string engine,string cwd,CancellationToken ct)
    {
        List<string> args=["app-server","--listen","stdio://"];
        args.AddRange(overrides);
        var pipe=new RpcPipe(EngineExecutable.FindExecutable(engine),args,cwd,null);
        var driver=new CodexRpcDriver(pipe,cwd,engine is "codex" or "traecli");
        try
        {
            await pipe.Request("initialize",new {clientInfo=new {name="ff-workbench",version="1"},capabilities=new {experimentalApi=true}},ct);
            await pipe.Notify("initialized",ct);
            pipe.Notice=driver.OnNotice;
            pipe.ServerRequest=driver.OnApproval;
            return driver;
        }
        catch { pipe.Dispose(); throw; }
    }
    public void Dispose()=>pipe.Dispose();
    public Action<EngineErrorNotice>? ErrorNotice { private get; set; }
    private EngineProtocolError? turnError;

    private static EngineProtocolError? ReadTurnError(JsonNode? node)
    {
        var error=EngineProtocolError.Read(node);
        if (node is not JsonObject detail || error==null) return error;
        var info=detail["codexErrorInfo"];
        var status=(info as JsonObject)?.FirstOrDefault().Value as JsonObject;
        return error with { Code=EngineProtocolError.Number(status?["httpStatusCode"]) ??
            EngineProtocolError.Field(info) ?? error.Code };
    }

    private void Update(string kind,object body)
    {
        var payload=JsonSerializer.SerializeToNode(body)!.AsObject();
        payload["sessionUpdate"]=kind;
        Notice("session/update",new JsonObject {["sessionId"]=session,["update"]=payload});
    }
    private void OnNotice(string method,JsonNode? data)
    {
        if (session==null || (string?)data?["threadId"]!=session) return;
        if (beforeTurnAck!=null)
        {
            if (beforeTurnAck.Count>=256) throw new IOException("等待轮次确认时收到过多事件");
            beforeTurnAck.Add((method,data));
            return;
        }
        if (method=="turn/started") return;
        if (method=="turn/completed" && (string?)data?["turn"]?["id"]==turn)
        {
            finished=(string?)data?["turn"]?["status"] ?? "failed";
            if (finished=="failed" && ReadTurnError(data?["turn"]?["error"]) is { } failure)
                turnError=new(failure.Text ?? turnError?.Text,failure.Code ?? turnError?.Code);
            return;
        }
        if (data?["turnId"]!=null && (string?)data["turnId"]!=turn) return;
        var item=data?["item"];
        switch (method)
        {
            case "error" when turn!=null && finished==null && ReadTurnError(data?["error"]) is { } error:
                bool retry=(bool?)data?["willRetry"]==true;
                turnError=error;
                ErrorNotice?.Invoke(new(error,true,retry));
                break;
            case "item/agentMessage/delta": case "item/reasoning/summaryTextDelta":
                Update(method.StartsWith("item/reasoning",StringComparison.Ordinal)?"agent_thought_chunk":"agent_message_chunk",
                    new {content=new {type="text",text=(string?)data?["delta"]}}); break;
            case "item/started": case "item/completed":
                if ((string?)item?["type"] is "commandExecution" or "mcpToolCall" or "fileChange")
                    Update(method=="item/started"?"tool_call":"tool_call_update",new {toolCallId=(string?)item["id"],
                        title=(string?)(item["command"]??item["tool"]??item["type"]),
                        kind=(string?)item["type"],server=(string?)item["server"],
                        status=(string?)item["status"]??(method=="item/started"?"in_progress":"completed"),
                        rawInput=item["arguments"]??item["command"]??item["changes"], rawOutput=item["error"]??item["aggregatedOutput"]??item["result"]});
                break;
            case "thread/tokenUsage/updated":
                Update("usage_update",new {used=(long?)data?["tokenUsage"]?["last"]?["totalTokens"],size=(long?)data?["tokenUsage"]?["modelContextWindow"]}); break;
            case "thread/settings/updated":
                var config=data?["threadSettings"];
                model=(string?)config?["model"] ?? model; effort=(string?)config?["effort"] ?? effort;
                Update("config_option_update",new {configOptions=Options()}); break;
        }
    }
    private async Task<object?> OnApproval(string method,JsonNode? data,CancellationToken ct)
    {
        if (method is not ("item/commandExecution/requestApproval" or "item/fileChange/requestApproval")) return null;
        if (Permission==null || turn==null || (string?)data?["threadId"]!=session || (string?)data?["turnId"]!=turn) return new {decision="decline"};
        var request=JsonSerializer.SerializeToNode(new {sessionId=session,requiresExplicitConsent=data?["networkApprovalContext"]!=null,toolCall=new {title=(string?)(data?["command"]??data?["reason"])??method},
            options=new[]{new {kind="allow_once",optionId="once"}}});
        var answer=JsonSerializer.SerializeToNode(await Permission(request,ct));
        return new {decision=(string?)answer?["outcome"]?["optionId"]=="once" ? "accept" : "decline"};
    }

    private JsonArray Options()
    {
        var entries=models.Select(m=>new {value=(string?)m?["id"],name=(string?)(m?["displayName"]??m?["id"])}).ToList();
        var strengths=models.FirstOrDefault(m=>(string?)m?["id"]==model)?["supportedReasoningEfforts"] as JsonArray ?? [];
        return JsonSerializer.SerializeToNode(new object[]{
            new {id="model",currentValue=model,options=entries},
            new {id="reasoning_effort",currentValue=effort,options=strengths.Select(s=>new {value=(string?)s?["reasoningEffort"],name=(string?)s?["reasoningEffort"]})}
        })!.AsArray();
    }
    private async Task<JsonNode> Bind(string? target,string? selectedModel,string? selectedEffort,CancellationToken ct,bool replay=false)
    {
        var args=new JsonObject {["cwd"]=cwd};
        if (target!=null) args["threadId"]=target;
        if (approvalPolicy!=null) args["approvalPolicy"]=approvalPolicy;
        if (selectedModel!=null) args["model"]=selectedModel;
        if (selectedEffort!=null) args["config"]=new JsonObject {["model_reasoning_effort"]=selectedEffort};
        var result=await pipe.Request(target==null?"thread/start":"thread/resume",args,ct);
        string? actual=(string?)result["thread"]?["id"];
        if (actual==null || (target!=null && target!=actual)) throw new WorkbenchError("原厂 RPC 返回了其他会话");
        session=actual; model=(string?)result["model"]; effort=(string?)result["reasoningEffort"];
        if (replay && result["thread"]?["turns"] is JsonArray history) Replay(history);
        return new JsonObject {["sessionId"]=session,["configOptions"]=Options()};
    }

    private void Replay(JsonArray history)
    {
        foreach (var turn in history)
        foreach (var item in turn?["items"] as JsonArray ?? [])
        {
            switch ((string?)item?["type"])
            {
                case "userMessage":
                    string text=string.Join("\n",(item!["content"] as JsonArray ?? [])
                        .Where(part=>(string?)part?["type"]=="text").Select(part=>(string?)part?["text"]));
                    if (text.Length>0) Update("user_message_chunk",new {content=new {text}});
                    break;
                case "agentMessage":
                    Update("agent_message_chunk",new {content=new {text=(string?)item!["text"]}});
                    break;
                case "reasoning":
                    string summary=string.Join("\n",(item!["summary"] as JsonArray ?? []).Select(part=>(string?)part));
                    if (summary.Length>0) Update("agent_thought_chunk",new {content=new {text=summary}});
                    break;
                case "commandExecution": case "mcpToolCall": case "fileChange":
                    var id=(string?)item!["id"];
                    var title=(string?)(item["tool"]??item["type"]);
                    Update("tool_call",new {toolCallId=id,title,kind=(string?)item["type"],server=(string?)item["server"],
                        rawInput=item["command"]??item["arguments"]??item["changes"]});
                    Update("tool_call_update",new {toolCallId=id,title,kind=(string?)item["type"],status=(string?)item["status"],
                        rawOutput=item["error"]??item["aggregatedOutput"]??item["result"]});
                    break;
            }
        }
    }

    public async Task<JsonNode> Request(string method,object parameters,CancellationToken ct)
    {
        var p=JsonSerializer.SerializeToNode(parameters)!;
        switch (method)
        {
            case "session/new": case "session/resume":
                models=(await pipe.Request("model/list",new {limit=100},ct))["data"] as JsonArray ?? [];
                var binding=await Bind((string?)p["sessionId"],null,null,ct,replay:method=="session/resume");
                if (method=="session/new")
                {
                    // Persist the thread before a user can switch terminal modes without sending a first turn.
                    await pipe.Request("thread/name/set",new {threadId=session,name=(string?)p["title"] ?? "工作台会话"},ct);
                }
                return binding;
            case "session/set_config_option":
                return (string?)p["configId"] switch {
                    "model"=>await Bind(session,(string?)p["value"],null,ct),
                    "reasoning_effort"=>await Bind(session,model,(string?)p["value"],ct),
                    _=>throw new EngineRpcError(method,-32601,"不支持该配置")
                };
            case "session/set_approval":
                string? previous=approvalPolicy;
                approvalPolicy=(string?)p["policy"];
                try { return await Bind(session,model,effort,ct); }
                catch { approvalPolicy=previous; throw; }
            case "session/set_info":
                return await pipe.Request("thread/name/set",new {threadId=session,name=(string?)p["title"]},ct);
            case "session/close": return new JsonObject();
            case "session/steer":
                string expected;
                Task<JsonNode> response;
                lock (steerGate)
                {
                    if (!CanSteer || turn is not { } active || pendingSteer is {IsCompleted:false})
                        throw new EngineRpcError("turn/steer",null,"当前轮次已无法追加");
                    expected=active;
                    pendingSteer=response=pipe.RequestDuringRead("turn/steer",new {threadId=session,expectedTurnId=expected,input=p["prompt"]},ct);
                }
                JsonNode accepted;
                try { accepted=await response; }
                catch (EngineRpcError error) when (error.Code==-32601) { steerUnsupported=true; throw; }
                if ((string?)accepted["turnId"]!=expected) throw new IOException("追加回执轮次不匹配");
                return accepted;
            case "session/prompt":
                finished=null;turn=null;turnError=null;cancelling=false;
                var pending=new List<(string Method,JsonNode? Data)>();
                beforeTurnAck=pending;
                try
                {
                    var reply=await pipe.Request("turn/start",new {threadId=session,input=p["prompt"]},ct);
                    turn=(string?)reply["turn"]?["id"];
                    if (string.IsNullOrWhiteSpace(turn)) throw new IOException("引擎未确认轮次 ID");
                    steerAvailable=true;
                    Notice(IPlatformTerminalDriver.PromptAccepted,new JsonObject {["sessionId"]=session});
                }
                finally { beforeTurnAck=null; }
                try
                {
                    foreach (var notice in pending) OnNotice(notice.Method,notice.Data);
                    if (cancelling) await Notify("session/cancel",new {},ct);
                    while (finished==null) await pipe.Read(ct);
                    await DrainSteerResponse(ct);
                    if (finished=="failed") throw new EngineRpcError(method,null,turnError ?? new(null));
                    return new JsonObject {["stopReason"]=finished=="completed"?"end_turn":finished};
                }
                finally { lock (steerGate) { steerAvailable=false; pendingSteer=null; } }
            default: throw new EngineRpcError(method,-32601,"未提供该操作");
        }
    }
    private async Task DrainSteerResponse(CancellationToken ct)
    {
        Task<JsonNode>? response;
        lock (steerGate)
        {
            steerAvailable=false;
            response=pendingSteer;
        }
        if (response is not {IsCompleted:false}) return;
        // turn/completed can precede the response to a concurrent turn/steer.
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        while (!response.IsCompleted)
        {
            var read=pipe.Read(deadline.Token);
            if (await Task.WhenAny(read,response)==response) await deadline.CancelAsync();
            try { await read; }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && response.IsCompleted) { }
        }
    }
    public Task Notify(string method,object parameters,CancellationToken ct)
    {
        if (method!="session/cancel") throw new EngineRpcError(method,-32601,"未提供该操作");
        cancelling=true;
        return turn==null ? Task.CompletedTask : pipe.SendRequest("turn/interrupt",new {threadId=session,turnId=turn},ct);
    }
}
