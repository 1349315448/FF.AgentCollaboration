using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Application;

// One paid upstream for the entire host. The browser never speaks provider protocol.
internal sealed class VoiceSessionService(VoiceGateway gateway,WorkbenchEvents events)
{
    private int occupied;
    private long retryAfter;
    private static readonly TimeProvider Clock=TimeProvider.System;
    private sealed record End(string Outcome,string Message);
    private static readonly End Cancelled=new("cancelled","通话已结束");
    private static readonly End Quota=new("quota_exhausted","额度不足，语音已停用。请更换密钥或等额度重置后再开启");
    private static readonly End Limited=new("rate_limited","请求过于频繁，请稍后再试");
    private static readonly End Error=new("error","语音服务连接失败，请检查密钥、模型和地址");

    internal async Task Run(VoiceScope owner,string mode,WebSocket browser,CancellationToken disconnected,string? topicId,string view)
    {
        if(mode is not ("ptt" or "continuous")){await Finish(browser,new("blocked","无效通话模式"));return;}
        if(Interlocked.CompareExchange(ref occupied,1,0)!=0)
        {await Finish(browser,new("blocked","已有语音通话，请先挂断"));return;}
        var start=Clock.GetTimestamp();
        var end=Cancelled;
        CancellationToken revision=default;
        string? profileId=null;
        bool opened=false;
        var diagnostic=new VoiceDiagnostic();
        try
        {
            var (options,revoked)=gateway.Start(owner);
            revision=revoked;
            profileId=options.ProfileId;
            opened=true;
            if(Environment.TickCount64<retryAfter)end=Limited;
            else
            {
                using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(disconnected,revoked,
                    events.PageClosed(owner.Page,owner.Device),owner.Local?events.LocalExposure:default);
                lifetime.CancelAfter(TimeSpan.FromSeconds(options.MaxCallSeconds));
                try
                {
                    end=await Relay(owner,mode,options,topicId,view,browser,diagnostic,disconnected,lifetime.Token);
                }
                finally
                {
                    lifetime.Cancel();
                    if(revoked.IsCancellationRequested) end=new("blocked","语音授权已变更");
                    else if(Clock.GetElapsedTime(start).TotalSeconds>=options.MaxCallSeconds-.1)
                        end=new("cancelled","已达单次时长上限");
                }
                if(end==Limited)retryAfter=Environment.TickCount64+30000;
            }
        }
        catch(WorkbenchError e){end=new("blocked",e.Message);}
        catch(OperationCanceledException e) {
            if(e is TaskCanceledException && end==Cancelled && !disconnected.IsCancellationRequested && !revision.IsCancellationRequested){
                diagnostic.Code="timeout";end=Error;
            }
        }
        catch(Exception e) when(e is WebSocketException or JsonException or InvalidOperationException or
            FormatException or ArgumentException or IOException or HttpRequestException)
        {
            if(e is WebSocketException)diagnostic.Stage="socket";
            end=diagnostic.Code switch {
                "credit_balance_exhausted" or "insufficient_quota" or "billing_not_active"=>Quota,
                "429" or "rate_limit_exceeded" or "rate_limited" or "rate_limit_error" or "Throttling"=>Limited,
                _=>diagnostic.Http==429?Limited:Error
            };
            if(end==Limited)retryAfter=Environment.TickCount64+30000;
        }
        finally
        {
            try
            {
                if(opened)
                {
                    var disabled=gateway.End(owner,mode,end.Outcome,start,revision,profileId,
                        end.Outcome is "executed" or "cancelled"?null:diagnostic.Describe((int?)browser.CloseStatus??(diagnostic.Stage=="socket"?1006:null)));
                    if(end==Quota && !disabled)end=new("quota_exhausted","原语音配置额度已用尽，当前配置未停用");
                }
                await Finish(browser,end);
            }
            finally {Volatile.Write(ref occupied,0);}
        }
    }

    private static async Task Finish(WebSocket browser,End end)
    {
        using var timeout=new CancellationTokenSource(1000);
        try
        {
            if(browser.State==WebSocketState.Open)
                await Send(browser,new {type="end",outcome=end.Outcome,message=end.Message},timeout.Token);
            if(browser.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await browser.CloseOutputAsync(WebSocketCloseStatus.NormalClosure,"",timeout.Token);
        }
        catch(Exception e) when(e is WebSocketException or OperationCanceledException or InvalidOperationException)
        {browser.Abort();}
    }

    private static Task Send(WebSocket socket,object payload,CancellationToken ct)=>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(payload).AsMemory(),WebSocketMessageType.Text,true,ct).AsTask();

    private static async Task<JsonObject?> Read(WebSocket socket,int limit,CancellationToken ct)
    {
        var buffer=new byte[8192];
        using var bytes=new MemoryStream();
        while(true)
        {
            var frame=await socket.ReceiveAsync(buffer.AsMemory(),ct);
            if(frame.MessageType==WebSocketMessageType.Close)return null;
            if(frame.MessageType!=WebSocketMessageType.Text || bytes.Length+frame.Count>limit)throw new JsonException();
            bytes.Write(buffer,0,frame.Count);
            if(frame.EndOfMessage)return JsonNode.Parse(bytes.GetBuffer().AsSpan(0,(int)bytes.Length))?.AsObject()??throw new JsonException();
        }
    }

    private static bool HasSound(byte[] pcm)
    {
        for(int i=0;i<pcm.Length;i+=2)
            if(System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i)) is >256 or < -256)
                return true;
        return false;
    }

    private async Task<End> Relay(VoiceScope owner,string mode,VoiceOptions options,string? topicId,string view,
        WebSocket browser,VoiceDiagnostic diagnostic,CancellationToken disconnected,CancellationToken ct)
    {
        var provider=new VoiceProvider(options,gateway.Discover(owner),diagnostic);
        var turn=new VoiceTurn(gateway,owner,options,provider,provider.Endpoint(),diagnostic,mode,topicId,view);
        var client=Read(browser,32768,disconnected);
        Task Stage(string text)=>Send(browser,new {type="stage",text},ct);
        async Task<JsonObject> Wait(Task<JsonObject> response)
        {
            while(await Task.WhenAny((Task)client,response)==client)
            {
                var cmd=await client;
                if(cmd==null || (string?)cmd["type"]=="cancel")throw new OperationCanceledException();
                if((string?)cmd["type"]!="navigated")throw new JsonException();
                client=Read(browser,32768,disconnected);
            }
            return await response;
        }
        async Task<object> Navigate(VoiceNavigation nav)
        {
            var requestId=Guid.NewGuid().ToString("N");
            var deadline=Task.Delay(8000,ct);
            await Send(browser,new {type="navigate",requestId,topicId=nav.Id,view=nav.View,item=nav.Item==null?null:new {post=nav.Item.Post,key=nav.Item.Key,link=nav.Item.Link,name=nav.Item.Name}},ct);
            while(await Task.WhenAny(deadline,client)==client)
            {
                var ack=await client;
                if(ack==null || (string?)ack["type"]=="cancel")throw new OperationCanceledException();
                client=Read(browser,32768,disconnected);
                if((string?)ack["type"]!="navigated" || (string?)ack["requestId"]!=requestId)continue;
                return gateway.Switched(owner,nav,(string?)ack["topicId"]==nav.Id &&
                    (bool?)ack["ready"]==true && (string?)ack["view"]==nav.View && !deadline.IsCompleted,mode,ct);
            }
            ct.ThrowIfCancellationRequested();
            await Send(browser,new {type="navigationExpired",requestId},ct);
            return gateway.Switched(owner,nav,false,mode,ct);
        }
        diagnostic.Stage="capture";
        await Send(browser,new {type="ready",rate=VoiceProvider.Rate},ct);
        using var pcm=new MemoryStream();
        var last=Clock.GetTimestamp();
        var countdown=-1;
        var heard=false;
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(1));
        var tick=timer.WaitForNextTickAsync(ct).AsTask();
        while(true)
        {
            ct.ThrowIfCancellationRequested();
            if(await Task.WhenAny(client,tick)==tick)
            {
                await tick;
                tick=timer.WaitForNextTickAsync(ct).AsTask();
                var left=options.SilenceHangupSeconds-(int)Clock.GetElapsedTime(last).TotalSeconds;
                if(left<=0)return new("cancelled","静音超时");
                if(left!=countdown && (left<=10 || countdown>=0)){
                    countdown=left<=10?left:-1;
                    await Send(browser,new {type="silence",seconds=countdown},ct);
                }
                continue;
            }
            var input=await client;
            if(input==null){
                diagnostic.Stage="socket";
                return browser.CloseStatus is WebSocketCloseStatus.NormalClosure or WebSocketCloseStatus.EndpointUnavailable?Cancelled:Error;
            }
            if((string?)input["type"]=="cancel")return Cancelled;
            client=Read(browser,32768,disconnected);
            switch((string?)input["type"])
            {
                case "navigated":continue;
                case "discard":pcm.SetLength(0);heard=false;continue;
                case "audio":
                    var block=Convert.FromBase64String((string?)input["data"]??"");
                    if(block.Length is 0 or >16384 || block.Length%2!=0 ||
                        pcm.Length+block.Length>VoiceProvider.Rate*2*30)return Error;
                    if(HasSound(block)){heard=true;last=Clock.GetTimestamp();}
                    pcm.Write(block);
                    continue;
                case "commit":break;
                default:return Error;
            }
            VoiceResult result;
            if(!heard || pcm.Length<VoiceProvider.Rate*2*.12)result=new("未识别");
            else
            {
                await Stage("理解中");
                result=await turn.Execute(pcm.ToArray(),Stage,Navigate,Wait,ct);
            }
            if(result.Hangup)return Cancelled;
            if(result.Draft is {} draft)
            {
                await Stage("待确认");
                await Send(browser,new {type="card",card=JsonSerializer.SerializeToElement(draft.Card,JsonSerializerOptions.Web),
                    topic=draft.Topic,recipient=draft.Recipient,node=draft.Node},ct);
                return Cancelled;
            }
            await Send(browser,new {type="turn",text=result.Text},ct);
            if(mode=="ptt")return new("executed","已完成");
            pcm.SetLength(0);heard=false;last=Clock.GetTimestamp();
            diagnostic.Stage="capture";diagnostic.Http=null;
        }
    }
}
