using System.Net;
using System.Text;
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

    // 在岗只订阅撤权。没有麦克风音频、供应商连接或通话占位。
    private async Task Standby(VoiceScope owner,WebSocket browser,CancellationToken disconnected)
    {
        try
        {
            var (options,revoked)=gateway.Start(owner);
            if(string.IsNullOrWhiteSpace(options.ApiKey)){await Finish(browser,new("blocked","请先配置密钥"));return;}
            using var guard=CancellationTokenSource.CreateLinkedTokenSource(disconnected,revoked,
                events.PageClosed(owner.Page,owner.Device),owner.Local?events.LocalExposure:default);
            await Send(browser,new {type="standby",topics=options.AllowedTopicIds},guard.Token);
            await browser.ReceiveAsync(new byte[1].AsMemory(),guard.Token);
            await Finish(browser,Cancelled);
        }
        catch(WorkbenchError){await Finish(browser,new("blocked","无权限"));}
        catch(Exception ex) when(ex is OperationCanceledException or WebSocketException){browser.Abort();}
    }

    internal async Task Run(VoiceScope owner,string mode,WebSocket browser,CancellationToken disconnected,string? topicId,string? briefing,string view)
    {
        if(mode=="standby"){await Standby(owner,browser,disconnected);return;}
        if(mode is not ("ptt" or "continuous")){await Finish(browser,new("blocked","无效通话模式"));return;}
        if(Interlocked.CompareExchange(ref occupied,1,0)!=0)
        {await Finish(browser,new("blocked","已有语音通话，请先挂断"));return;}
        var start=Clock.GetTimestamp();
        var end=Cancelled;
        CancellationToken revision=default;
        string? profileId=null;
        bool opened=false;
        using var socket=new ClientWebSocket();
        try
        {
            var (options,revoked)=gateway.Start(owner);
            if(briefing!=null && (mode!="continuous" || options.AllowedTopicIds?.Contains(briefing)!=true))
                throw new WorkbenchError("应答小组未获授权",WorkbenchFailure.Forbidden);
            revision=revoked;
            profileId=options.ProfileId;
            opened=true;
            if(Environment.TickCount64<retryAfter)end=Limited;
            else
            {
                var provider=VoiceProvider.Create(options);
                var target=provider.Configure(socket,options);
                var tools=VoiceProvider.Functions(gateway.Discover(owner));
                using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(disconnected,revoked,
                    events.PageClosed(owner.Page,owner.Device),owner.Local?events.LocalExposure:default);
                lifetime.CancelAfter(TimeSpan.FromSeconds(options.MaxCallSeconds));
                using var close=lifetime.Token.Register(socket.Abort);
                try
                {
                    end=await Relay(owner,mode,options,provider,target,tools,topicId,briefing,view,browser,socket,disconnected,lifetime.Token);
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
        catch(OperationCanceledException) { /* page, hard limit or disconnect */ }
        catch(WebSocketException) when(socket.HttpStatusCode==HttpStatusCode.TooManyRequests)
        {end=Limited;retryAfter=Environment.TickCount64+30000;}
        catch(WebSocketException) when(end!=Cancelled || disconnected.IsCancellationRequested){ /* closed */ }
        catch(Exception e) when(e is WebSocketException or JsonException or InvalidOperationException or
            FormatException or ArgumentException or IOException or HttpRequestException){end=Error;}
        finally
        {
            socket.Abort();
            try
            {
                if(opened)
                {
                    var disabled=gateway.End(owner,mode,end.Outcome,start,revision,profileId);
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

    private static End Failure(JsonObject envelope)
    {
        var error=envelope["error"]??envelope["response"]?["status_details"]?["error"]??envelope;
        var code=error["code"]?.ToString();
        var type=error["type"]?.ToString();
        static bool IsQuota(string? value)=>value is "insufficient_quota" or "billing_not_active" or "credit_balance_exhausted";
        if(IsQuota(code)||IsQuota(type))return Quota;
        return code is "429" or "rate_limit_exceeded" or "rate_limited" || type=="rate_limit_error" ||
            error["status"]?.ToString()=="429" || envelope["status"]?.ToString()=="429"?Limited:Error;
    }

    private async Task<End> Relay(VoiceScope owner,string mode,VoiceOptions options,VoiceProvider provider,
        Uri target,object tools,string? topicId,string? briefing,string view,WebSocket browser,ClientWebSocket upstream,CancellationToken disconnected,CancellationToken ct)
    {
        bool continuous=mode=="continuous";
        var client=Read(browser,32768,disconnected);
        var connect=upstream.ConnectAsync(target,ct);
        var first=await Task.WhenAny(connect,client,Task.Delay(10000,ct));
        if(first!=connect)return first==client?Cancelled:new("error","语音服务连接超时，已挂断");
        await connect;
        var refs=new VoiceRefs();
        var instructions=VoiceProvider.Instructions(gateway.Initial(owner,refs,topicId,view,briefing,ct),options);
        await Send(upstream,provider.Update(tools,continuous,instructions),ct);
        var source=Read(upstream,1024*1024,ct);
        using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        var tick=timer.WaitForNextTickAsync(ct).AsTask();
        bool ready=false,committed=false,follow=false;
        bool heard=false,speech=false,waiting=false,answered=false;
        var last=Clock.GetTimestamp();
        int countdown=-1;
        var calls=new HashSet<string>();
        // 工具事件可能晚于同一轮的音频。只播放已完整结束且不含工具的回答。
        using var audio=new MemoryStream();
        bool switching=false,silent=false,failedTool=false;
        Task Stage(string text)=>Send(browser,new {type="stage",text},ct);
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
        while(true)
        {
            ct.ThrowIfCancellationRequested();
            await Task.WhenAny(tick,client,source);
            if(tick.IsCompleted)
            {
                await tick;
                tick=timer.WaitForNextTickAsync(ct).AsTask();
                var elapsed=Clock.GetElapsedTime(last).TotalSeconds;
                if(!ready && elapsed>=10)return new("error","语音服务未就绪，已挂断");
                var left=options.SilenceHangupSeconds-(int)elapsed;
                if(left<=0)return new("cancelled",waiting?"等待语音回复超时，已挂断":
                    speech?"未检测到说话结束，已挂断":heard?"有收音但服务未识别语音，已挂断":"静音超时，已挂断");
                if(left!=countdown && (left<=10 || countdown>=0)){
                    countdown=left<=10?left:-1;
                    await Send(browser,new {type="silence",seconds=countdown},ct);
                }
            }
            if(client.IsCompleted)
            {
                var input=await client;
                if(input==null)return Cancelled;
                var action=(string?)input["type"];
                if(action=="cancel"){
                    await Send(upstream,new {type="input_audio_buffer.clear"},ct);
                    return Cancelled;
                }
                if(action=="navigated"){client=Read(browser,32768,disconnected);continue;}
                if(!ready || committed)return Error;
                if(action=="audio"){
                    var data=(string?)input["data"]??"";
                    var pcm=Convert.FromBase64String(data);
                    if(pcm.Length is 0 or >16384 || pcm.Length%2!=0)return Error;
                    if(HasSound(pcm)){
                        if(!continuous)last=Clock.GetTimestamp();
                        else heard=true;
                    }
                    await Send(upstream,new {type="input_audio_buffer.append",audio=data},ct);
                }else if(action=="commit" && !continuous){
                    committed=true;
                    await Stage("理解中");
                    await Send(upstream,new {type="input_audio_buffer.commit"},ct);
                    await Send(upstream,new {type="response.create"},ct);
                }else return Error;
                client=Read(browser,32768,disconnected);
            }
            if(!source.IsCompleted)continue;
            var ev=await source;
            if(ev==null)return Error;
            switch((string?)ev["type"])
            {
                case "error":return Failure(ev);
                case "session.updated" when !ready:
                    ready=true;
                    await Send(browser,new {type="ready",rate=provider.Rate},ct);
                    break;
                case "input_audio_buffer.speech_started" when continuous:
                case "input_audio_buffer.speech_stopped" when continuous:
                    switching=false;
                    speech=(string?)ev["type"]=="input_audio_buffer.speech_started";
                    waiting=!speech;
                    answered=false;
                    last=Clock.GetTimestamp();
                    await Send(browser,new {type="speech",active=speech},ct);
                    if(!speech)await Stage("理解中");
                    break;
                case "response.output_audio.delta":
                case "response.audio.delta":
                    var bytes=Convert.FromBase64String((string?)ev["delta"]??"");
                    if(bytes.Length==0)break;
                    if(audio.Length+bytes.Length>3*1024*1024)return Error;
                    if(!follow && !silent)audio.Write(bytes);
                    last=Clock.GetTimestamp();
                    break;
                case "response.function_call_arguments.done":
                    var id=(string?)ev["call_id"];
                    if(string.IsNullOrEmpty(id) || calls.Count>=64 || !calls.Add(id))return Error;
                    var name=(string?)ev["name"]??"";
                    var valid=VoiceTools.Valid(name,(string?)ev["arguments"]??"{}",out var args);
                    audio.SetLength(0);
                    object result;
                    await Stage(VoiceTools.Stage(name,args));
                    if(!valid)result=new VoiceFailure("unsupported_action",[]);
                    else if((name is "voice_switch_topic" or "voice_open_view" or "voice_open_item") && switching)
                        result=new VoiceFailure("switch_unconfirmed",[]);
                    else result=gateway.Call(owner,name,args,refs,mode,ct,topicId);
                    if(name=="voice_hangup" && valid)
                    {
                        upstream.Abort();
                        return new("cancelled","已结束通话");
                    }
                    if(result is VoiceNavigation nav)
                    {
                        switching=true;
                        result=await Navigate(nav);
                        last=Clock.GetTimestamp();
                        if(result is not VoiceFailure)
                        {
                            silent=true;
                            topicId=nav.Id;
                            await Stage(nav.View==null?"已切 "+string.Concat(nav.Label.EnumerateRunes().Take(6)):"已打开");
                        }
                    }
                    if(result is VoiceDraft draft){
                        upstream.Abort();
                        await Stage("待确认");
                        await Send(browser,new {type="card",card=JsonSerializer.SerializeToElement(draft.Card,JsonSerializerOptions.Web),
                            topic=draft.Topic,recipient=draft.Recipient,node=draft.Node},ct);
                        return Cancelled;
                    }
                    if(result is VoiceFailure failure)
                        await Stage(failure.Reason switch {
                            "ambiguous_target"=>"有重名","external_denied"=>"无权限",
                            "expired"=>"已过期",
                            "unsupported_action" when !owner.Local && args.Action=="folder"=>"仅限主电脑",
                            _ when name is "voice_open_item" or "voice_open_view"=>"未打开",
                            _ when name=="voice_switch_topic"=>"未确认",_=>"未识别"
                        });
                    await Send(upstream,new {type="conversation.item.create",item=new {type="function_call_output",call_id=id,
                        output=VoiceMap.Json(result)}},ct);
                    failedTool|=result is VoiceFailure;
                    follow=failedTool || !silent;
                    break;
                case "response.done":
                    if((string?)ev["response"]?["status"]=="failed")return Failure(ev);
                    failedTool=false;
                    if(!follow)switching=false;
                    if(silent)
                    {
                        answered=true;
                        heard=waiting=speech=silent=false;
                        audio.SetLength(0);
                    }
                    if(!follow && audio.Length>0 && (string?)ev["response"]?["status"] is null or "completed")
                    {
                        answered=true;
                        heard=waiting=speech=false;
                        for(int i=0;i<audio.Length;i+=6000)
                            await Send(browser,new {type="audio",data=Convert.ToBase64String(audio.GetBuffer(),i,
                                Math.Min(6000,(int)audio.Length-i))},ct);
                    }
                    audio.SetLength(0);
                    if(follow){follow=false;await Send(upstream,new {type="response.create"},ct);}
                    else if(committed || briefing!=null)return new("executed","已完成");
                    else if(continuous && !answered && !speech)
                        await Send(browser,new {type="no-audio"},ct);
                    answered=false;
                    break;
            }
            source=Read(upstream,1024*1024,ct);
        }
    }
}
