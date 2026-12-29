using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Application;

// One paid upstream for the entire host. The browser never speaks provider protocol.
internal sealed partial class VoiceSessionService(VoiceGateway gateway,WorkbenchEvents events)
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
        if(mode is not ("ptt" or "continuous" or "dictation")){await Finish(browser,new("blocked","无效通话模式"));return;}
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
            var (options,revoked)=gateway.Start(owner,mode=="dictation"?topicId??"":null);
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
                    end=mode=="dictation"
                        ?await Dictate(browser,options,new VoiceProvider(options,Array.Empty<object>(),diagnostic).Endpoint(),diagnostic,disconnected,lifetime.Token)
                        :options.Realtime
                            ?await RelayRealtime(owner,mode,options,topicId,view,browser,diagnostic,disconnected,lifetime.Token)
                            :await Relay(owner,mode,options,topicId,view,browser,diagnostic,disconnected,lifetime.Token);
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

    internal static Task Send(WebSocket socket,object payload,CancellationToken ct)=>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(payload).AsMemory(),WebSocketMessageType.Text,true,ct).AsTask();

    internal static async Task<JsonObject?> Read(WebSocket socket,int limit,CancellationToken ct)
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

    private sealed class Interrupted(bool merge):Exception {internal bool Merge=>merge;}

    private async Task<End> Relay(VoiceScope owner,string mode,VoiceOptions options,string? topicId,string view,
        WebSocket browser,VoiceDiagnostic diagnostic,CancellationToken disconnected,CancellationToken ct)
    {
        var provider=new VoiceProvider(options,gateway.Discover(owner),diagnostic);
        var turn=new VoiceTurn(gateway,owner,options,provider,provider.Endpoint(),diagnostic,mode,topicId,view);
        using var memory=turn.Memory;
        (string Id,VoiceRecipient Target)? submission=null;
        bool Observe(JsonObject frame)
        {
            var key=(string?)frame["data"];
            switch((string?)frame["type"]){
                case "display":memory.Display(key);return true;
                case "submitted":
                    if(submission is {} item && key==item.Id){
                        submission=null;
                        var message=gateway.Enqueued(owner,item.Target,item.Id);
                        memory.Receipt(item.Target.Name,message);
                    }
                    return true;
                default:return false;
            }
        }
        var client=Read(browser,32768,disconnected);
        // A grant never enters the prompt. Only the focused editor can arm it for the next utterance.
        (VoiceRecipient To,string Token,long Started)? offered=null,armed=null;
        var activeTopic=topicId;
        var sequence=0;
        var revision=0;
        var candidates=0;
        int? awaiting=null;
        var job=Guid.NewGuid().ToString("N")[..8];
        bool Accept(JsonObject input){
            var number=(int?)input["seq"]??sequence+1;
            if(number!=sequence+1)return false;
            sequence=number;awaiting=null;
            memory.Begin(sequence,activeTopic);
            turn.Scene(input["scene"] as JsonObject);
            return true;
        }
        var asrAvailable=true;
        try{using var recognizer=new VoiceTranscriber(options,provider.Endpoint(),diagnostic);recognizer.Address();}
        catch(WorkbenchError) when(!provider.TextOnly){asrAvailable=false;}
        async Task Present(VoiceEdit edit)
        {
            offered=null;
            if(mode=="continuous" && !turn.ManualOnly && asrAvailable && edit.Choices is [{Node:null} to] &&
                edit.Operation is not ("reply" or "talk" or "clear"))
                offered=(to,Guid.NewGuid().ToString("N"),Clock.GetTimestamp());
            candidates=edit.Choices.Length>1?sequence:0;
            awaiting=candidates==0?sequence:null;
            memory.Propose(edit);
            memory.Action(candidates==0?"建议"+edit.Operation:"待选人",candidates==0?edit.Choices[0].Name:edit.Choices.Length.ToString());
            await Send(browser,new {type="compose",seq=sequence,missing=memory.MissingTranscript,history=turn.History,edit=JsonSerializer.SerializeToElement(edit,JsonSerializerOptions.Web),
                manualOnly=turn.ManualOnly,ticket=offered?.Token},ct);
        }
        Task Stage(string text)=>Send(browser,new {type="stage",text,seq=sequence},ct);
        using var caption=new VoiceCaption();
        CancellationTokenSource? running=null;
        VoiceTurn? checkpoint=null;
        bool InterruptedBy(JsonObject command)=>mode=="continuous" && (string?)command["type"]=="interrupt";
        void Abandon()
        {
            memory.Interrupt();awaiting=null;
            armed=offered=null;
            candidates=0;
            caption.Dispose();
            if(checkpoint!=null)turn=checkpoint;
            checkpoint=null;
        }
        async Task<JsonObject> Wait(Task<JsonObject> response)
        {
            while(await Task.WhenAny((Task)client,response)==client)
            {
                var cmd=await client;
                if(cmd==null || (string?)cmd["type"]=="cancel")throw new OperationCanceledException();
                client=Read(browser,32768,disconnected);
                if(Observe(cmd))continue;
                if(InterruptedBy(cmd))
                {
                    running!.Cancel();
                    caption.Dispose();
                    try{await response;}
                    catch(Exception e) when(running.IsCancellationRequested && e is OperationCanceledException or IOException or HttpRequestException or WebSocketException or ObjectDisposedException)
                    { /* The cancelled upstream is drained before reuse of the diagnostic state. */ }
                    throw new Interrupted((string?)cmd["data"]=="merge");
                }
                if((string?)cmd["type"]!="navigated")throw new JsonException();
            }
            return await response;
        }
        async Task<string?> TranscribeOnce(byte[] audio)
        {
            try{return (string?)(await Wait(Recognize(options,provider.Endpoint(),diagnostic,audio,running!.Token)))["text"];}
            catch(Exception e) when(!ct.IsCancellationRequested && diagnostic.Code==null && diagnostic.Http is not 429 &&
                e is WebSocketException or HttpRequestException or TaskCanceledException or WorkbenchError or JsonException or IOException)
            {
                // Optional recovery failed. Never substitute generated text for an ASR final.
                return null;
            }
        }
        async Task<object> Navigate(VoiceNavigation nav)
        {
            var requestId=Guid.NewGuid().ToString("N");
            var deadline=Task.Delay(8000,ct);
            await Send(browser,new {type="navigate",seq=sequence,requestId,topicId=nav.Id,view=nav.View,item=nav.Item==null?null:new {post=nav.Item.Post,key=nav.Item.Key,link=nav.Item.Link,name=nav.Item.Name}},ct);
            while(await Task.WhenAny(deadline,client)==client)
            {
                var ack=await client;
                if(ack==null || (string?)ack["type"]=="cancel")throw new OperationCanceledException();
                client=Read(browser,32768,disconnected);
                if(Observe(ack))continue;
                if(InterruptedBy(ack))throw new Interrupted(false);
                if((string?)ack["type"]!="navigated" || (string?)ack["requestId"]!=requestId)continue;
                if((bool?)ack["ready"]==true && (string?)ack["topicId"]==nav.Id)activeTopic=nav.Id;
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
        string? earlier=null;
        // A compose frame can cross an interrupt during the client's onset check.
        // Keep one short-lived copy only until its editor receipt or next input.
        (byte[] Audio,string? Final,long At)? proposed=null;
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(1));
        var tick=timer.WaitForNextTickAsync(ct).AsTask();
        while(true)
        {
            ct.ThrowIfCancellationRequested();
            var next=await Task.WhenAny(client,tick);
            if(proposed is {} old && Clock.GetElapsedTime(old.At).TotalSeconds>1)proposed=null;
            if(turn.Expire())
            {
                armed=offered=null;
                await Send(browser,new {type="forgotten"},ct);
            }
            if(next==tick)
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
            if(Observe(input))continue;
            var crossed=proposed;
            proposed=null;
            switch((string?)input["type"])
            {
                case "navigated":continue;
                case "changed":
                    checkpoint=null;armed=offered=null;submission=null;awaiting=null;
                    candidates=0;revision=0;earlier=null;
                    activeTopic=(string?)input["topic"];
                    turn.Changed(activeTopic,(bool?)input["empty"]==true);
                    continue;
                case "interrupt" when mode=="continuous":
                    Abandon();
                    earlier=null;pcm.SetLength(0);heard=false;
                    if(crossed is {} draft && (string?)input["data"]=="merge"){
                        pcm.Write(draft.Audio);earlier=draft.Final;heard=true;
                    }
                    continue;
                case "listen" when mode=="continuous" && !caption.Active:
                    if(armed?.Token!=(string?)input["ticket"])armed=null;
                    offered=null;
                    if(provider.TextOnly || armed!=null){
                        await caption.Start(options,provider.Endpoint(),diagnostic,ct);
                        if(pcm.Length>0)
                            foreach(var part in AdaptCapture(pcm.ToArray(),caption.Rate).Chunk(3200))await caption.Append(part);
                    }
                    continue;
                case "reply":turn.ReplyTo((string?)input["data"]);continue;
                case "dismissPreview" when mode=="continuous":
                    var inserted=(string?)input["data"]=="insert";
                    checkpoint=null;awaiting=null;candidates=revision=0;armed=offered=null;
                    earlier=null;caption.Dispose();pcm.SetLength(0);heard=false;
                    turn.DismissPreview(inserted);
                    await Send(browser,new {type="turn",text=CallContext.Dismissed(inserted),reset=true,
                        missing=memory.MissingTranscript,history=turn.History},ct);
                    continue;
                case "forget":
                    checkpoint=null;submission=null;awaiting=null;turn.Forget();candidates=0;armed=offered=null;
                    await Send(browser,new {type="turn",text="已清除记忆，保留草稿",reset=true,missing=false,history=turn.History},ct);
                    continue;
                case "undo":
                    if(!Accept(input))return Error;
                    armed=offered=null;
                    memory.Action("撤销请求");
                    var undo=turn.Undo(ct);
                    if(undo.Edit is {} editBack)await Present(editBack);
                    else await Send(browser,new {type="turn",text=undo.Text},ct);
                    continue;
                case "composed":
                    if(awaiting!=sequence || pcm.Length!=0 || (int?)input["seq"] is int ack && ack!=sequence){continue;}
                    checkpoint=null;
                    awaiting=null;
                    revision=(int?)input["revision"]??0;
                    activeTopic=(string?)input["data"]??"";
                    turn.Composed(activeTopic,(bool?)input["filled"]);
                    memory.Scope(activeTopic);memory.Draft("已落稿，未发送");
                    armed=offered is {} offer && offer.To.TopicId==activeTopic && offer.Token==(string?)input["ticket"]
                        ?offer with {Started=Clock.GetTimestamp()}:null;
                    offered=null;
                    continue;
                case "choose":
                    if(heard || candidates==0 || ((int?)input["batch"]??candidates)!=candidates || !Accept(input))return Error;
                    memory.Action("选择", (string?)input["data"]??"");
                    candidates=0;
                    if(turn.Pick((string?)input["data"]??"",ct).Edit is {} choice)
                        await Present(choice);
                    else await Send(browser,new {type="turn",text="候选已失效，请重新指定"},ct);
                    continue;
                case "discard":earlier=null;caption.Dispose();pcm.SetLength(0);heard=false;continue;
                case "audio":
                    var block=Convert.FromBase64String((string?)input["data"]??"");
                    if(block.Length is 0 or >16384 || block.Length%2!=0 ||
                        pcm.Length+block.Length>VoiceProvider.Rate*2*30)return Error;
                    if(HasSound(block)){heard=true;last=Clock.GetTimestamp();}
                    pcm.Write(block);
                    if(caption.Active && await caption.Append(AdaptCapture(block,caption.Rate)) is {} partial)
                        await Send(browser,new {type="partial",seq=sequence+1,text=partial},ct);
                    continue;
                case "commit":
                    if(!Accept(input))return Error;
                    candidates=0;
                    if(revision!=0 && (int?)input["revision"]!=revision)armed=null;
                    break;
                default:return Error;
            }
            using var operation=CancellationTokenSource.CreateLinkedTokenSource(ct);
            running=operation;
            string? transcript=null;
            checkpoint=turn;
            turn=turn.Snapshot();
            try
            {
                var pending=armed;
                armed=offered=null;
                VoiceResult result;
                if(!heard || pcm.Length<VoiceProvider.Rate*2*.12)result=new("未识别");
                else
                {
                    var began=Clock.GetTimestamp();
                    await Stage("理解中");
                    if(provider.TextOnly || pending!=null)
                    {
                        try{transcript=(string?)(await Wait(caption.Active?caption.Complete():Recognize(options,provider.Endpoint(),diagnostic,pcm.ToArray(),running.Token)))["text"];}
                        catch(Exception e) when(pending!=null && !ct.IsCancellationRequested && e is WebSocketException or
                            HttpRequestException or OperationCanceledException or WorkbenchError or JsonException or IOException)
                        {
                            if(diagnostic.Code!=null)throw;
                            return new("blocked","无法核实语音，请手动发送");
                        }
                    }
                    caption.Dispose();
                    if(earlier==null && pending is {} check && IsSendConfirmation(transcript))
                    {
                        if(check.To.TopicId!=activeTopic || Clock.GetElapsedTime(check.Started)>TimeSpan.FromSeconds(15))
                            return new("blocked","确认过期，请手动发送");
                        ct.ThrowIfCancellationRequested();
                        gateway.CheckRecipient(owner,check.To);
                        gateway.Step(owner,began,$"{job}/{sequence} 核实确认语句 · 转写1 推理0");
                        // A confirmed phrase consumes the draft, not the call. The browser
                        // resumes capture only after the normal chat endpoint acknowledges it.
                        checkpoint=null;
                        turn.FinishDraft();
                        revision=0;
                        memory.User(transcript);
                        var opId=Guid.NewGuid().ToString("N");
                        submission=(opId,check.To);
                        memory.Submitted(check.To.Name);
                        await Send(browser,new {type="confirmed",seq=sequence,ticket=check.Token,opId},ct);
                        earlier=null;pcm.SetLength(0);heard=false;last=Clock.GetTimestamp();
                        diagnostic.Stage="capture";diagnostic.Http=null;
                        continue;
                    }
                    var audio=pcm.ToArray();
                    long lastDelta=0;
                    result=await turn.Execute(audio,Stage,Navigate,Wait,running.Token,transcript,
                        asrAvailable && transcript==null?()=>TranscribeOnce(audio):null,earlier,
                        text=>{
                            if(Clock.GetElapsedTime(lastDelta)<TimeSpan.FromMilliseconds(90))return Task.CompletedTask;
                            lastDelta=Clock.GetTimestamp();
                            return Send(browser,new {type="delta",seq=sequence,text},running.Token);
                        });
                    if(mode=="continuous"){
                        var phase=result.Edit!=null?turn.Candidates>1?"等待选人":"核对草稿":
                            result.ResetDraft?"停止":result.Text?.Contains("正文")==true?"核对正文":
                            turn.Candidates>0?"保留候选":turn.Preview!=null?"待补收件人":"返回";
                        gateway.Step(owner,began,$"{job}/{sequence} {phase} · 候选{turn.Candidates} 原稿{(revision>0?1:0)} 转写{turn.Recognitions} 推理{turn.Calls} 输入{turn.InputBytes}B");
                    }
                }
                if(result.Hangup)return Cancelled;
                if(result.Edit is {} edit){
                    proposed=(pcm.ToArray(),transcript,Clock.GetTimestamp());
                    await Present(edit);
                }
                else
                    await Send(browser,new {type="turn",seq=sequence,text=result.Text,display=memory.Offer(result.Text),missing=memory.MissingTranscript,expired=memory.Expired!=null,reset=result.ResetDraft,preview=result.Fallback??turn.Preview,history=turn.History},ct);
                if(mode=="ptt")return new("executed","已完成");
                if(result.Edit==null)checkpoint=null;
            }
            catch(Interrupted interruption)
            {
                Abandon();
                // Only unfinished speech can be extended. A merged utterance has no ticket.
                if(interruption.Merge && pcm.Length<=VoiceProvider.Rate*2*25){
                    earlier=transcript;
                    diagnostic.Stage="capture";diagnostic.Http=null;
                    continue;
                }
            }
            finally{caption.Dispose();running=null;}
            earlier=null;pcm.SetLength(0);heard=false;last=Clock.GetTimestamp();
            diagnostic.Stage="capture";diagnostic.Http=null;
        }
    }
}
