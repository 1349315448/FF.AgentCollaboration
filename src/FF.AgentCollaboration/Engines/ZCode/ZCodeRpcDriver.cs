using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Engines;

internal sealed class ZCodeRpcDriver(RpcPipe pipe,string cwd) : IPlatformTerminalDriver
{
    private readonly string client=Guid.NewGuid().ToString("N");
    private string? session,commandId,epoch,finished;
    private EngineProtocolError? turnError;
    private long seq=-1,revision;
    private bool resync;
    private string? subscription;
    private readonly ZCodeWireFrames frames=new();
    private JsonArray interactions=[];
    private readonly HashSet<string> answered=[];
    private readonly Dictionary<long,(string Kind,string Text)> rows=[];
    private readonly ConcurrentDictionary<string,byte> addedCommands=new();
    private readonly HashSet<string> activeTurns=[];
    private volatile bool sendingText;
    public bool CanSteer => sendingText;
    public Action<string,JsonNode?> Notice {private get;set;}=(_,_)=>{};
    public Action<EngineErrorNotice>? ErrorNotice {private get;set;}
    public Func<JsonNode?,CancellationToken,Task<object>>? Permission {private get;set;}

    internal static async Task<IPlatformTerminalDriver> Open(string cwd,CancellationToken ct)
    {
        var pipe=new RpcPipe(EngineExecutable.FindExecutable("zcode"),["app-server","--stdio","--cwd",cwd],cwd,null,bareEnvelope:true);
        var driver=new ZCodeRpcDriver(pipe,cwd);
        try
        {
            await pipe.Request("runtime/capabilities",new {},ct);
            pipe.Notice=driver.Frame;
            return driver;
        }
        catch { pipe.Dispose(); throw; }
    }
    public void Dispose()=>pipe.Dispose();
    private object Envelope(string type,object payload,string? id=null) => new {clientId=client,commandId=id??Guid.NewGuid().ToString("D"),
        sessionId=session,type,payload,issuedAt=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),baseRevision=revision};
    private async Task<JsonNode> Command(string type,object payload,CancellationToken ct,string? id=null)
    {
        var reply=await pipe.Request("v4/command",Envelope(type,payload,id),ct);
        string? status=(string?)reply["status"];
        if (status is not ("accepted" or "noop" or "duplicate"))
            throw new EngineRpcError(type,null,EngineProtocolError.Read(reply["error"]) ??
                new(EngineProtocolError.Field(reply["message"])));
        if (type=="sendText" && status=="accepted")
        {
            sendingText=finished==null;
            Notice(IPlatformTerminalDriver.PromptAccepted,new JsonObject {["sessionId"]=session});
        }
        return reply["result"] ?? new JsonObject();
    }
    private async Task Subscribe(CancellationToken ct)
    {
        frames.Clear();
        seq=-1;resync=false;subscription=null;
        var ack=await pipe.Request("v4/conversation/subscribe",new {topic="conversation/"+session,connectionId=client,clientMode="desktop-continuous"},ct);
        subscription=(string?)ack["subscriptionId"];
        while (seq<0) await pipe.Read(ct);
    }
    private void Update(string kind,object body)
    {
        var update=JsonSerializer.SerializeToNode(body)!.AsObject();update["sessionUpdate"]=kind;
        Notice("session/update",new JsonObject {["sessionId"]=session,["update"]=update});
    }
    private void Row(JsonNode? row)
    {
        if (row==null || commandId==null) return;
        if ((string?)row["turnId"] is not { } rowTurn) return;
        if ((string?)row["sourceCommandId"] is { } source && (source==commandId || addedCommands.ContainsKey(source)))
            activeTurns.Add(rowTurn);
        if (!activeTurns.Contains(rowTurn)) return;
        string? kind=(string?)row["kind"];
        if (kind=="turnHeader" && (string?)row["state"] is "completedSuccess" or "completedInterrupted" or "failed")
        {
            string? state=(string?)row["state"];
            if (state=="failed")
            {
                turnError=EngineProtocolError.Read(row["error"]) ?? new(null);
                ErrorNotice?.Invoke(new(turnError,true));
            }
            activeTurns.Remove(rowTurn);
            if (activeTurns.Count==0) finished=state=="completedSuccess"?"end_turn":"cancelled";
        }
        if (row["rowId"]==null) return;
        long id=(long)row["rowId"]!;
        if (kind is "assistantText" or "reasoning")
        {
            string current=(string?)row["text"]??"",previous=rows.GetValueOrDefault(id).Text??"";
            if (current!=previous) Update(kind=="reasoning"?"agent_thought_chunk":"agent_message_chunk",
                new {content=new {text=current.StartsWith(previous,StringComparison.Ordinal)?current[previous.Length..]:current}});
            rows[id]=(kind,current);
        }
        else if (kind=="toolCall")
        {
            string status=(string?)row["status"] switch {"error"=>"failed","success"=>"completed",_=>"in_progress"};
            Update(status=="in_progress"?"tool_call":"tool_call_update",new {
                toolCallId=id.ToString(),title=(string?)row["toolName"],status,rawInput=row["input"],rawOutput=row["error"]??row["output"]});
        }
    }
    private void Replay(JsonArray savedRows)
    {
        foreach (var row in savedRows)
        {
            string? kind=(string?)row?["kind"];
            string? update=kind switch {
                "userText" or "userMessage" => "user_message_chunk",
                "assistantText" => "agent_message_chunk",
                "reasoning" => "agent_thought_chunk",
                _ => null
            };
            if (update!=null && (string?)row?["text"] is {Length:>0} text)
                Update(update,new {content=new {text}});
            if (kind=="toolCall")
            {
                string? id=row!["rowId"]?.ToJsonString();
                string? title=(string?)row["toolName"];
                Update("tool_call",new {toolCallId=id,title,rawInput=row["input"]});
                Update("tool_call_update",new {toolCallId=id,title,status=(string?)row["status"]=="error"?"failed":"completed",
                    rawOutput=row["error"]??row["output"]});
            }
        }
    }
    private void Frame(string method,JsonNode? data)
    {
        if (method!="v4/conversation/frame" || data==null) return;
        var wire=data["kind"]!=null ? data : data["frame"] ?? data;
        if ((string?)wire["topic"]!="conversation/"+session ||
            (subscription!=null && (string?)wire["subscriptionId"] is {} owner && owner!=subscription)) return;
        var frame=frames.Read(wire);
        if (frame==null) return;
        if ((string?)frame["topic"]!="conversation/"+session || (string?)frame["subscriptionId"]!=(string?)wire["subscriptionId"])
            throw new IOException("ZCode 帧的会话或订阅不一致");
        var payload=frame["payload"];
        if (payload==null) throw new IOException("当前 ZCode 帧编码未受支持");
        if (payload["snapshot"] is JsonObject snapshot && (string?)snapshot["sessionId"]==session)
        {
            epoch=(string?)snapshot["logEpoch"];seq=(long?)snapshot["seq"]??-1;
            revision=(long?)snapshot["revision"]??0;
            interactions=snapshot["pendingInteractions"] as JsonArray??[];
            var snapshotRows=snapshot["rows"]?["window"] as JsonArray??[];
            if (commandId==null) Replay(snapshotRows);
            else foreach (var row in snapshotRows) Row(row);
            return;
        }
        if (seq<0) return;
        long end=(long?)frame["toSeq"]??-1;
        if ((string?)frame["logEpoch"]!=epoch || (end>seq && (long?)frame["fromSeq"]!=seq)) { resync=true; return; }
        if (end<=seq || resync) return;
        foreach (var delta in payload["deltas"] as JsonArray??[])
        {
            switch ((string?)delta?["op"])
            {
                case "row.appended": case "row.upserted": Row(delta["row"]); break;
                case "row.delta":
                    if ((long?)delta["rowId"] is long id && rows.TryGetValue(id,out var item) && (string?)delta["append"] is string part)
                    {
                        Update(item.Kind=="reasoning"?"agent_thought_chunk":"agent_message_chunk",new {content=new {text=part}});
                        rows[id]=(item.Kind,item.Text+part);
                    }
                    break;
                case "state.updated":
                    var patch=delta["patch"];
                    revision=(long?)patch?["revision"]??revision;
                    if (patch?["pendingInteractions"] is JsonArray pending) interactions=pending;
                    break;
            }
        }
        seq=end;
    }
    private async Task HandlePermissions(CancellationToken ct)
    {
        foreach (var item in interactions.ToArray())
        {
            if (activeTurns.Count==0 || (string?)item?["turnId"] is {} owner && !activeTurns.Contains(owner)) continue;
            if ((string?)item?["kind"]!="permission" || (string?)item["interactionId"] is not { } id || !answered.Add(id)) continue;
            var payload=item["payload"];
            var choices=payload?["options"] as JsonArray??[];
            var allowed=choices.FirstOrDefault(o=>(string?)o?["kind"]=="allowOnce");
            var denied=choices.FirstOrDefault(o=>(string?)o?["kind"]=="deny");
            string? selected=(string?)denied?["optionId"];
            if (Permission!=null && (string?)allowed?["optionId"] is string once)
            {
                var answer=await Permission(JsonSerializer.SerializeToNode(new {sessionId=session,toolCall=new {title=(string?)payload?["toolName"]},
                    options=new[]{new {kind="allow_once",optionId=once}}}),ct);
                if ((string?)JsonSerializer.SerializeToNode(answer)?["outcome"]?["optionId"]==once) selected=once;
            }
            if (selected==null) throw new EngineRpcError("resolveInteraction",null,"当前审批需要原生终端");
            await Command("resolveInteraction",new {interactionId=id,answer=new {optionId=selected}},ct);
        }
    }
    public async Task<JsonNode> Request(string method,object parameters,CancellationToken ct)
    {
        var p=JsonSerializer.SerializeToNode(parameters)!;
        switch(method)
        {
            case "session/new":
                var created=await Command("createSession",new {workspaceId=cwd,permissionScope="session"},ct);
                session=(string?)created["sessionId"] ?? throw new WorkbenchError("ZCode 没有返回会话编号");
                await Subscribe(ct);
                return created;
            case "session/resume":
                session=(string?)p["sessionId"];
                await Subscribe(ct); return new JsonObject{["sessionId"]=session};
            case "session/set_info": return await Command("renameSession",new {title=(string?)p["title"]},ct);
            case "session/prompt":
                finished=null; turnError=null; commandId=Guid.NewGuid().ToString("D"); rows.Clear(); activeTurns.Clear();
                try
                {
                    await Command("sendText",new {text=(string?)p["prompt"]?[0]?["text"]},ct,commandId);
                    while (finished==null)
                    {
                        if (resync) await Subscribe(ct);
                        await HandlePermissions(ct);
                        if (finished==null) await pipe.Read(ct);
                    }
                    if (turnError!=null) throw new EngineRpcError(method,null,turnError);
                    return new JsonObject{["stopReason"]=finished};
                }
                finally { sendingText=false; commandId=null; addedCommands.Clear(); }
            case "session/steer":
                if (!CanSteer || (string?)p["sessionId"]!=session)
                    throw new EngineRpcError(method,null,"当前轮次不可追加");
                string added=Guid.NewGuid().ToString("D");
                addedCommands.TryAdd(added,0);
                try
                {
                    var accepted=await pipe.RequestDuringRead("v4/command",
                        Envelope("sendText",new {text=(string?)p["prompt"]?[0]?["text"]},added),ct);
                    if ((string?)accepted["status"]!="accepted")
                        throw new EngineRpcError(method,null,EngineProtocolError.Read(accepted["error"]) ??
                            new(EngineProtocolError.Field(accepted["message"])));
                    return accepted;
                }
                catch (EngineRpcError) { addedCommands.TryRemove(added,out _); throw; }
            case "session/close": return new JsonObject();
            default: throw new EngineRpcError(method,-32601,"当前 ZCode 引擎未提供此会话选项");
        }
    }
    public Task Notify(string method,object parameters,CancellationToken ct) =>
        method=="session/cancel" ? pipe.SendRequest("v4/command",Envelope("stop",new {}),ct) :
        throw new EngineRpcError(method,-32601,"未提供该操作");
}
