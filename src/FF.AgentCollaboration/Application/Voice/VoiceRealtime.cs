using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Application;

// Optional full-duplex Realtime WebSocket transport (OpenAI Realtime GA / DashScope Qwen-Omni Realtime).
// Disabled by default ("stream" mode). Tool execution and confirmation gates stay in the host layer.
internal sealed class VoiceRealtime(VoiceOptions options,Uri chat,object definitions,VoiceDiagnostic diagnostic) : IDisposable
{
    private ClientWebSocket ws=new();
    private int total,acoustic;
    internal bool Rotate=>total>1100000 || total-acoustic>38000;
    internal async Task Restart(string instructions,CancellationToken ct)
    {
        ws.Dispose();
        ws=new();
        total=acoustic=0;
        await Open(instructions,ct);
    }
    internal Task Update(string instructions,CancellationToken ct)=>
        Send("session.update",ct,session:qwen?new {instructions}:new {type="realtime",instructions});
    private readonly HttpMessageInvoker transport=new(new SocketsHttpHandler {AllowAutoRedirect=false,UseCookies=false});
    private readonly bool qwen=options.Provider=="qwen";
    internal int SampleRate=>qwen?16000:24000;
    internal static string DefaultModel(string provider)=>provider=="qwen"?"qwen3.8-omni-flash-realtime":"gpt-realtime";
    internal string Model=>VoiceProvider.Legacy(options.Model)?options.Model!:DefaultModel(options.Provider);

    internal Uri Address()
    {
        if(string.IsNullOrWhiteSpace(options.ApiKey))throw new WorkbenchError("请在主电脑配置语音 API Key");
        var model=Uri.EscapeDataString(Model);
        if(options.Endpoint is { } custom)
        {
            var uri=new Uri(custom);
            if(uri.Scheme is not ("https" or "wss"))throw new WorkbenchError("Realtime 线路需使用 HTTPS 或 WSS 地址");
            var path=uri.AbsolutePath.Contains("/realtime",StringComparison.OrdinalIgnoreCase)
                ?uri.AbsolutePath:(qwen?"/api-ws/v1/realtime":"/v1/realtime");
            return new UriBuilder(uri){Scheme="wss",Path=path,Query="model="+model,Fragment=""}.Uri;
        }
        return new UriBuilder(new Uri(chat,qwen?"/api-ws/v1/realtime":"/v1/realtime"))
            {Scheme="wss",Query="model="+model,Fragment=""}.Uri;
    }

    internal object SessionConfig(string instructions)
    {
        var tools=JsonSerializer.SerializeToElement(definitions).EnumerateArray()
            .Select(t=>new {type="function",name=t.GetProperty("name"),
                description=t.GetProperty("description"),parameters=t.GetProperty("inputSchema")}).ToArray();
        if(qwen)
            return new {
                modalities=new[]{"text"},
                instructions,
                tools,
                tool_choice="auto",
                turn_detection=new {type="server_vad"}
            };
        return new {
            type="realtime",
            instructions,
            output_modalities=new[]{"text"},
            audio=new {
                input=new {
                    format=new {type="audio/pcm",rate=SampleRate},
                    turn_detection=new {type="semantic_vad",eagerness="medium"}
                }
            },
            tools,
            tool_choice="auto"
        };
    }

    internal async Task Open(string instructions,CancellationToken ct)
    {
        diagnostic.Stage="realtime_connect";
        using var setup=CancellationTokenSource.CreateLinkedTokenSource(ct);
        setup.CancelAfter(TimeSpan.FromSeconds(10));
        ws.Options.SetRequestHeader("Authorization","Bearer "+options.ApiKey);
        if(qwen && options.WorkspaceId!=null)ws.Options.SetRequestHeader("X-DashScope-WorkSpace",options.WorkspaceId);
        await ws.ConnectAsync(Address(),transport,setup.Token);
        await Send("session.update",setup.Token,session:SessionConfig(instructions));
        while(true)
        {
            var msg=await Next(setup.Token);
            if((string?)msg["type"]=="session.updated")return;
        }
    }

    internal Task AppendAudio(byte[] pcm,CancellationToken ct)=>
        Send("input_audio_buffer.append",ct,audio:Convert.ToBase64String(pcm));

    internal Task CancelResponse(CancellationToken ct)=>Send("response.cancel",ct);

    internal async Task SendToolOutput(string callId,string json,CancellationToken ct)
    {
        await Send("conversation.item.create",ct,item:new {type="function_call_output",call_id=callId,output=json});
        await Send("response.create",ct);
    }

    private Task Send(string type,CancellationToken ct,string? audio=null,object? session=null,object? item=null)
    {
        var frame=new Dictionary<string,object> {["type"]=type,["event_id"]=Guid.NewGuid().ToString("N")};
        if(audio!=null)frame["audio"]=audio;
        if(session!=null)frame["session"]=session;
        if(item!=null)frame["item"]=item;
        total+=JsonSerializer.SerializeToUtf8Bytes(frame).Length;
        acoustic+=audio?.Length??0;
        CallContext.Budget(total,acoustic);
        return VoiceSessionService.Send(ws,frame,ct);
    }

    internal async Task<JsonObject> Next(CancellationToken ct)
    {
        var msg=await VoiceSessionService.Read(ws,256*1024,ct)??throw new WebSocketException();
        if((string?)msg["type"]=="error")
        {
            diagnostic.Failure(msg["error"]);
            throw new HttpRequestException();
        }
        if(msg["delta"] is JsonValue part && part.TryGetValue<string>(out var fragment))
            total+=System.Text.Encoding.UTF8.GetByteCount(fragment);
        return msg;
    }

    public void Dispose(){ws.Dispose();transport.Dispose();}
}
