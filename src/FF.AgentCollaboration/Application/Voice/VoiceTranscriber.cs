using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Application;

// One manual ASR item per capture. There are no tools or response generation on this socket.
internal sealed class VoiceTranscriber(VoiceOptions options,Uri chat,VoiceDiagnostic diagnostic) : IDisposable
{
    private readonly ClientWebSocket ws=new();
    private readonly bool qwen=options.Provider=="qwen";
    internal int Rate=>qwen?16000:24000;
    private readonly HttpMessageInvoker transport=new(new SocketsHttpHandler {AllowAutoRedirect=false,UseCookies=false});
    private const string Prefix="conversation.item.input_audio_transcription.";
    private volatile bool committed;

    internal static void CheckAddress(string? value,string? endpoint)
    {
        if(value==null)return;
        if(endpoint==null || !Uri.TryCreate(value,UriKind.Absolute,out var asr) || asr.Scheme!="wss" ||
           asr.UserInfo!="" || asr.Query!="" || asr.Fragment!="" || asr.IdnHost!=new Uri(endpoint).IdnHost ||
           asr.Port!=new Uri(endpoint).Port)
            throw new WorkbenchError("听写须填写与自定义 HTTPS 地址同主机同端口的 WSS 地址，不含凭据、查询参数和片段");
    }

    internal Uri Address()
    {
        CheckAddress(options.AsrEndpoint,options.Endpoint);
        var path=options.AsrEndpoint;
        if(options.Endpoint!=null && path==null)
        {
            var official=qwen
                ?(chat.IdnHost.EndsWith(".maas.aliyuncs.com",StringComparison.OrdinalIgnoreCase) ||
                    chat.IdnHost is "dashscope.aliyuncs.com" or "dashscope-intl.aliyuncs.com")
                    && chat.AbsolutePath=="/compatible-mode/v1/chat/completions"
                :chat.IdnHost=="api.openai.com" && chat.AbsolutePath=="/v1/chat/completions";
            if(!official)throw new WorkbenchError("此自定义线路尚未配置实时听写，请在主电脑填写同源 WSS 地址");
        }
        return new UriBuilder(path==null?new Uri(chat,qwen?"/api-ws/v1/realtime":"/v1/realtime"):new Uri(path))
            {Scheme="wss",Query=qwen?"model=qwen3-asr-flash-realtime":"intent=transcription"}.Uri;
    }

    internal async Task Open(CancellationToken ct)
    {
        diagnostic.Stage="asr";
        using var setup=CancellationTokenSource.CreateLinkedTokenSource(ct);
        setup.CancelAfter(TimeSpan.FromSeconds(10));
        ws.Options.SetRequestHeader("Authorization","Bearer "+options.ApiKey);
        if(qwen && options.WorkspaceId!=null)ws.Options.SetRequestHeader("X-DashScope-WorkSpace",options.WorkspaceId);
        await ws.ConnectAsync(Address(),transport,setup.Token);
        object session=qwen
            ?new {modalities=new[]{"text"},input_audio_format="pcm",sample_rate=Rate,turn_detection=(object?)null}
            :new {type="transcription",audio=new {input=new {format=new {type="audio/pcm",rate=Rate},
                transcription=new {model="gpt-live-transcribe"},turn_detection=(object?)null}}};
        await Send("session.update",setup.Token,session:session);
        while(true)
        {
            var msg=await Next(setup.Token);
            if((string?)msg["type"]=="session.updated")return;
        }
    }

    private Task Send(string type,CancellationToken ct,string? audio=null,object? session=null)
    {
        var frame=new Dictionary<string,object> {["type"]=type,["event_id"]=Guid.NewGuid().ToString("N")};
        if(audio!=null)frame["audio"]=audio;
        if(session!=null)frame["session"]=session;
        return VoiceSessionService.Send(ws,frame,ct);
    }

    private async Task<JsonObject> Next(CancellationToken ct)
    {
        var msg=await VoiceSessionService.Read(ws,128*1024,ct)??throw new WebSocketException();
        if((string?)msg["type"] is "error" or Prefix+"failed")
        {
            diagnostic.Failure(msg["error"]);
            throw new HttpRequestException();
        }
        return msg;
    }

    internal Task Append(byte[] bytes,CancellationToken ct)=>Send("input_audio_buffer.append",ct,Convert.ToBase64String(bytes));

    internal async Task Commit(CancellationToken ct)
    {
        committed=true;
        await Send("input_audio_buffer.commit",ct);
        if(qwen)await Send("session.finish",ct);
    }

    internal async Task<string> Result(Func<string,Task> preview,CancellationToken ct)
    {
        string partial="";
        string? item=null;
        while(true)
        {
            var msg=await Next(ct);
            var kind=(string?)msg["type"];
            if(kind=="session.finished")throw new WorkbenchError("未识别到完整语句");
            if(kind is not (Prefix+"text" or Prefix+"delta" or Prefix+"completed"))continue;
            if((string?)msg["item_id"] is {} id && (item??=id)!=id)throw new JsonException();
            if(kind==Prefix+"completed")
            {
                if(!committed || (string?)msg["transcript"] is not {Length:>0 and <=12000} final ||
                    string.IsNullOrWhiteSpace(final))throw new WorkbenchError("未识别到完整语句");
                return final;
            }
            partial=qwen?(string?)msg["text"]+(string?)msg["stash"]:partial+(string?)msg["delta"];
            if(partial.Length>12000)throw new WorkbenchError("听写内容过长，请分段输入");
            await preview(partial);
        }
    }

    public void Dispose(){ws.Dispose();transport.Dispose();}
}
