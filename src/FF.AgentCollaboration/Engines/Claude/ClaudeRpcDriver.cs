using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Processes;

namespace FF.AgentCollaboration.Engines;

internal sealed class ClaudeRpcDriver(string cwd) : IPlatformTerminalDriver
{
    internal const string OptionsVariable="FF_PLATFORM_CLAUDE_ARGS";
    private static string[] options=[];
    private static string? initialModel, initialEffort, initialMode;
    private readonly IReadOnlyList<ModelChoice> models=new ClaudeEngine(cwd).KnownModels;
    private readonly SemaphoreSlim writes=new(1);
    private readonly object followupGate=new();
    private readonly Dictionary<string,TaskCompletionSource<bool>> followups=[];
    private Process? child;
    private string? session;
    private string model=initialModel??"sonnet", effort=initialEffort??"medium", mode=initialMode??"default";
    private bool streamText, streamThought;
    private volatile bool interrupted;
    private volatile bool acceptingFollowups;
    public bool CanSteer => acceptingFollowups && !interrupted;
    private readonly Dictionary<int,(string Id,string Name,StringBuilder Input)> blocks=[];
    private readonly HashSet<string> emittedTools=[];
    public Action<string,JsonNode?> Notice { private get; set; }=(_,_)=>{};
    public Func<JsonNode?,CancellationToken,Task<object>>? Permission { private get; set; }

    internal static void TakeLaunchOptions()
    {
        string? raw=Environment.GetEnvironmentVariable(OptionsVariable);
        Environment.SetEnvironmentVariable(OptionsVariable,null);
        var args=JsonSerializer.Deserialize<string[]>(raw??"[]")??[];
        var extra=new List<string>();
        for (int i=0;i<args.Length;i++)
        {
            switch (args[i])
            {
                case "--model": initialModel=args[++i]; break;
                case "--effort": initialEffort=args[++i]; break;
                case "--permission-mode": initialMode=args[++i]; break;
                default: extra.Add(args[i]); break;
            }
        }
        options=extra.ToArray();
    }

    internal static async Task Probe(string cwd,CancellationToken ct)
    {
        var (code,help)=await EngineAuthentication.Command("claude",cwd,["--help"],ct);
        if (code!=0 || new[]{"--input-format","--output-format","--include-partial-messages","--replay-user-messages"}
                .Any(flag=>!help.Contains(flag,StringComparison.Ordinal)))
            throw new WorkbenchError("Claude CLI 不支持当前 stream-json 平台终端");
    }

    private void Update(string kind,object body)
    {
        var data=JsonSerializer.SerializeToNode(body)!.AsObject();
        data["sessionUpdate"]=kind;
        Notice("session/update",new JsonObject {["sessionId"]=session,["update"]=data});
    }

    private void Text(string kind,string? text)
    {
        if (!string.IsNullOrEmpty(text)) Update(kind,new {content=new {text}});
    }

    private JsonNode Configuration() => JsonSerializer.SerializeToNode(new {sessionId=session,configOptions=new object[]{
        new {id="model",currentValue=model,options=models.Select(m=>new {value=m.Id,name=m.Name})},
        new {id="reasoning_effort",currentValue=effort,options=new[]{"low","medium","high","max"}.Select(e=>new {value=e,name=e})}
    }})!;

    private async Task OpenProcess(bool resume,CancellationToken ct)
    {
        var start=HostCommand.Resolve(EngineExecutable.FindExecutable("claude"),
            ["--print","--verbose","--input-format","stream-json","--output-format","stream-json",
             "--include-partial-messages","--replay-user-messages","--permission-prompt-tool","stdio",
             "--model",model,"--effort",effort,"--permission-mode",mode,
             resume?"--resume":"--session-id",session!,..options]);
        start.WorkingDirectory=cwd;
        start.RedirectStandardInput=start.RedirectStandardOutput=start.RedirectStandardError=true;
        start.StandardInputEncoding=new UTF8Encoding(false);
        start.StandardOutputEncoding=Encoding.UTF8;
        child=Process.Start(start) ?? throw new IOException("Claude 进程无法启动");
        child.BeginErrorReadLine();
        try { await Control(new {subtype="initialize"},ct); }
        catch { Dispose(); throw; }
    }

    private async Task Write(object message,CancellationToken ct)
    {
        await writes.WaitAsync(ct);
        try
        {
            var process=child ?? throw new IOException("Claude 连接已断开");
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(),ct);
            await process.StandardInput.FlushAsync(ct);
        }
        finally { writes.Release(); }
    }
    private async Task<JsonObject> Read(CancellationToken ct)
    {
        var line=await (child ?? throw new IOException("Claude 连接已断开")).StandardOutput.ReadLineAsync(ct);
        return line==null ? throw new EndOfStreamException("Claude 关闭了协议输出")
            : JsonNode.Parse(line) as JsonObject ?? throw new IOException("Claude 返回了无效协议帧");
    }
    private async Task Control(object request,CancellationToken ct)
    {
        string id=Guid.NewGuid().ToString("D");
        await Write(new {type="control_request",request_id=id,request},ct);
        while (true)
        {
            var packet=await Read(ct);
            if ((string?)packet["type"]!="control_response" || (string?)packet["response"]?["request_id"]!=id) continue;
            if ((string?)packet["response"]?["subtype"]=="success") return;
            throw new EngineRpcError("control_request",null,(string?)packet["response"]?["error"]??"Claude 未确认控制操作");
        }
    }

    private void ToolStart(string id,string name,JsonNode? input)
    {
        if (emittedTools.Add(id)) Update("tool_call",new {toolCallId=id,title=name,rawInput=input,status="in_progress"});
    }

    private void Content(JsonNode? message,string type,bool replay)
    {
        var content=message?["content"];
        if (content is JsonValue value)
        {
            if (type=="user" && replay) Text("user_message_chunk",(string?)value);
            else if (type=="assistant" && !streamText) Text("agent_message_chunk",(string?)value);
            return;
        }
        foreach (var item in content as JsonArray ?? [])
        {
            switch ((string?)item?["type"])
            {
                case "text" when type=="user" && replay: Text("user_message_chunk",(string?)item?["text"]); break;
                case "text" when type=="assistant" && (replay || !streamText): Text("agent_message_chunk",(string?)item?["text"]); break;
                case "thinking" when replay || !streamThought: Text("agent_thought_chunk",(string?)item?["thinking"]); break;
                case "tool_use":
                    if (item?["id"]?.GetValue<string>() is string id)
                        ToolStart(id,(string?)item["name"]??"工具调用",item["input"]);
                    break;
                case "tool_result":
                    Update("tool_call_update",new {toolCallId=(string?)item?["tool_use_id"],status=(bool?)item?["is_error"]==true?"failed":"completed",
                        rawOutput=item?["content"]});
                    break;
            }
        }
    }

    private void Stream(JsonNode? frame)
    {
        int index=(int?)frame?["index"]??0;
        switch ((string?)frame?["type"])
        {
            case "message_start":
                streamText=streamThought=false;
                blocks.Clear();
                break;
            case "content_block_start":
                var block=frame?["content_block"];
                if ((string?)block?["type"]=="tool_use" && (string?)block?["id"] is { } id)
                {
                    string name=(string?)block["name"]??"工具调用";
                    blocks[index]=(id,name,new StringBuilder());
                    ToolStart(id,name,block["input"]);
                }
                break;
            case "content_block_delta":
                var delta=frame?["delta"];
                switch ((string?)delta?["type"])
                {
                    case "text_delta": streamText=true; Text("agent_message_chunk",(string?)delta?["text"]); break;
                    case "thinking_delta": streamThought=true; Text("agent_thought_chunk",(string?)delta?["thinking"]); break;
                    case "input_json_delta" when blocks.TryGetValue(index,out var part):
                        part.Input.Append((string?)delta?["partial_json"]);
                        break;
                }
                break;
            case "content_block_stop" when blocks.Remove(index,out var tool) && tool.Input.Length>0:
                Update("tool_call_update",new {toolCallId=tool.Id,title=tool.Name,status="in_progress",rawInput=tool.Input.ToString()});
                break;
        }
    }

    private async Task Approve(JsonObject packet,CancellationToken ct)
    {
        var request=packet["request"];
        object data=new {behavior="deny",message="工作台未授权此操作"};
        if (Permission!=null && (string?)request?["subtype"]=="can_use_tool")
        {
            var input=request?["input"];
            bool explicitConsent=request?["blocked_path"]!=null || (bool?)request?["requires_explicit_consent"]==true;
            var options=new[]{new {kind="allow_once",optionId="once"}};
            var answer=await Permission(JsonSerializer.SerializeToNode(new {sessionId=session,requiresExplicitConsent=explicitConsent,
                toolCall=new {title=(string?)request?["tool_name"],rawInput=input},options}),ct);
            if ((string?)JsonSerializer.SerializeToNode(answer)?["outcome"]?["optionId"]=="once")
                data=new {behavior="allow",updatedInput=input};
        }
        await Write(new {type="control_response",response=new {subtype="success",request_id=(string?)packet["request_id"],response=data}},ct);
    }

    public Action<EngineErrorNotice>? ErrorNotice { private get; set; }

    private static EngineProtocolError ResultError(JsonNode packet,EngineProtocolError? assistant)
    {
        string? text=EngineProtocolError.Field(packet["result"]);
        if (packet["errors"] is JsonArray errors)
        {
            string details=string.Join("\n",errors.Select(EngineProtocolError.Field)
                .Where(message=>!string.IsNullOrWhiteSpace(message)).Distinct());
            if (details.Length>0) text=details;
        }
        string? subtype=EngineProtocolError.Field(packet["subtype"]);
        return new(string.IsNullOrWhiteSpace(text)?assistant?.Text:text,
            EngineProtocolError.Number(packet["api_error_status"]) ?? assistant?.Code ?? (subtype=="success" ? null : subtype));
    }

    public async Task<JsonNode> Request(string method,object parameters,CancellationToken ct)
    {
        var args=JsonSerializer.SerializeToNode(parameters)!;
        switch (method)
        {
            case "session/new": case "session/resume":
                session=(string?)args["sessionId"] ?? Guid.NewGuid().ToString("D");
                bool resume=method=="session/resume" && ClaudeHistory.HasConversation(cwd,session,ct);
                if (resume)
                    foreach (var item in ClaudeHistory.Transcript(cwd,session,ct))
                        if ((string?)item["type"] is "user" or "assistant") Content(item["message"],(string)item["type"]!,true);
                await OpenProcess(resume,ct);
                return Configuration();
            case "session/set_config_option":
                var value=(string?)args["value"];
                if ((string?)args["configId"]=="model" && models.Any(m=>m.Id==value))
                {
                    await Control(new {subtype="set_model",model=value},ct);
                    model=value!;
                }
                else if ((string?)args["configId"]=="reasoning_effort" && value is "low" or "medium" or "high" or "max")
                {
                    string previous=effort;
                    Dispose();
                    effort=value;
                    try { await OpenProcess(ClaudeHistory.HasConversation(cwd,session!,ct),ct); }
                    catch
                    {
                        effort=previous;
                        if (!ct.IsCancellationRequested) await OpenProcess(ClaudeHistory.HasConversation(cwd,session!,ct),ct);
                        throw new EngineRpcError(method,null,"Claude 未接受此推理档位");
                    }
                }
                else throw new EngineRpcError(method,-32601,"Claude 未提供该选项");
                return Configuration();
            case "session/set_approval":
                // Workbench approval decides stdio permission prompts. Retain the CLI's editing or plan mode.
                return Configuration();
            case "session/close": Dispose(); return new JsonObject();
            case "session/prompt":
                return await Prompt(args["prompt"],ct);
            case "session/steer":
                if ((string?)args["sessionId"]!=session)
                    throw new EngineRpcError(method,null,"会话已经切换");
                string followupId=Guid.NewGuid().ToString("D");
                TaskCompletionSource<bool> echoed=new(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (followupGate)
                {
                    if (!CanSteer) throw new EngineRpcError(method,null,"当前轮次不可追加");
                    followups.Add(followupId,echoed);
                }
                try
                {
                    await UserFrame(followupId,args["prompt"],ct);
                    await echoed.Task.WaitAsync(ct);
                    return new JsonObject();
                }
                finally { lock (followupGate) followups.Remove(followupId); }
            default: throw new EngineRpcError(method,-32601,"Claude 未提供此操作");
        }
    }

    private Task UserFrame(string uuid,JsonNode? content,CancellationToken ct) =>
        Write(new {type="user",uuid,session_id=session,message=new {role="user",content},parent_tool_use_id=(string?)null},ct);

    private async Task<JsonNode> Prompt(JsonNode? prompt,CancellationToken ct)
    {
        streamText=streamThought=interrupted=false;
        emittedTools.Clear();
        blocks.Clear();
        string uuid=Guid.NewGuid().ToString("D");
        EngineProtocolError? assistantError=null;
        try
        {
            await UserFrame(uuid,prompt,ct);
            acceptingFollowups=true;
            using var resultDrain=CancellationTokenSource.CreateLinkedTokenSource(ct);
            while (true)
            {
                var packet=await Read(resultDrain.Token);
                switch ((string?)packet["type"])
                {
                    case "user":
                        if ((string?)packet["uuid"]==uuid)
                            Notice(IPlatformTerminalDriver.PromptAccepted,new JsonObject {["sessionId"]=session});
                        else if ((string?)packet["uuid"] is { } echoedId)
                        {
                            lock (followupGate)
                                if (followups.Remove(echoedId,out var echo))
                                {
                                    echo.TrySetResult(true);
                                    resultDrain.CancelAfter(Timeout.InfiniteTimeSpan);
                                }
                        }
                        Content(packet["message"],"user",false);
                        break;
                    case "assistant":
                        if (EngineProtocolError.Field(packet["error"]) is { } code)
                        {
                            string text=string.Join("\n",(packet["message"]?["content"] as JsonArray ?? [])
                                .OfType<JsonObject>().Where(block=>(string?)block["type"]=="text")
                                .Select(block=>EngineProtocolError.Field(block["text"])));
                            assistantError=new(text,code);
                            ErrorNotice?.Invoke(new(assistantError,true));
                        }
                        else
                        {
                            assistantError=null;
                            Content(packet["message"],"assistant",false);
                        }
                        break;
                    case "stream_event":
                        if (EngineProtocolError.Field(packet["event"]?["type"])=="error" &&
                            EngineProtocolError.Read(packet["event"]?["error"]) is { } streamed)
                        {
                            assistantError=streamed with {Code=EngineProtocolError.Field(packet["event"]?["error"]?["type"]) ?? streamed.Code};
                            ErrorNotice?.Invoke(new(assistantError,TurnScoped:true));
                        }
                        else Stream(packet["event"]);
                        break;
                    case "auth_status" when EngineProtocolError.Field(packet["error"]) is { } authError:
                        ErrorNotice?.Invoke(new(new(authError),TurnScoped:false));
                        break;
                    case "system" when EngineProtocolError.Field(packet["subtype"])=="api_retry":
                        ErrorNotice?.Invoke(new(new(EngineProtocolError.Field(packet["error"]),
                            EngineProtocolError.Number(packet["error_status"])),TurnScoped:true,WillRetry:true));
                        break;
                    case "control_request": await Approve(packet,ct); break;
                    case "result":
                        var usages=packet["modelUsage"] as JsonObject;
                        var usage=usages?.FirstOrDefault().Value;
                        if (usage?["contextWindow"] is { } size)
                            Update("usage_update",new {used=((long?)usage["inputTokens"]??0)+((long?)usage["cacheReadInputTokens"]??0)+
                                ((long?)usage["cacheCreationInputTokens"]??0)+((long?)usage["outputTokens"]??0),size});
                        if (!interrupted && ((bool?)packet["is_error"]==true || assistantError!=null))
                            throw new EngineRpcError("session/prompt",null,ResultError(packet,assistantError));
                        lock (followupGate)
                        {
                            if (!interrupted && followups.Count>0)
                            {
                                resultDrain.CancelAfter(TimeSpan.FromSeconds(8));
                                continue;
                            }
                            acceptingFollowups=false;
                        }
                        return new JsonObject {["stopReason"]=interrupted?"cancelled":"end_turn"};
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new IOException("Claude 未返回追加消息的回显"); }
        finally
        {
            lock (followupGate)
            {
                acceptingFollowups=false;
                foreach (var pending in followups.Values) pending.TrySetException(new IOException("Claude 追加回执未确认"));
                followups.Clear();
            }
        }
    }

    public Task Notify(string method,object parameters,CancellationToken ct)
    {
        if (method!="session/cancel") throw new EngineRpcError(method,-32601,"Claude 未提供此操作");
        interrupted=true;
        return Write(new {type="control_request",request_id=Guid.NewGuid().ToString("D"),request=new {subtype="interrupt"}},ct);
    }

    public void Dispose()
    {
        var process=Interlocked.Exchange(ref child,null);
        if (process==null) return;
        using (process)
        {
            if (process.HasExited) return;
            process.StandardInput.Close();
            if (!process.WaitForExit(1500))
            {
                try { process.Kill(entireProcessTree:true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                process.WaitForExit();
            }
        }
    }
}
