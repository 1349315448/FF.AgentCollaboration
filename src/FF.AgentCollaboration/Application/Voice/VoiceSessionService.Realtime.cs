using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Shared;

namespace FF.AgentCollaboration.Application;

internal sealed partial class VoiceSessionService
{
    private async Task<End> RelayRealtime(VoiceScope owner,string mode,VoiceOptions options,string? topicId,string view,
        WebSocket browser,VoiceDiagnostic diagnostic,CancellationToken disconnected,CancellationToken ct)
    {
        var definitions=gateway.Discover(owner);
        var provider=new VoiceProvider(options,definitions,diagnostic);
        using var memory=new CallContext(Clock);
        var refs=memory.Refs;
        var scene="";
        var composition=new VoiceComposition(mode=="continuous");
        var current=topicId;
        var activeView=view;
        string Seed()=>VoiceProvider.Instructions(CallContext.Safe(gateway.Initial(owner,refs,current,activeView,ct)),options)
            +memory.Prompt(scene,composition.Context,null,9000);
        var instructions=Seed();
        using var realtime=new VoiceRealtime(options,provider.Endpoint(),definitions,diagnostic);
        await realtime.Open(instructions,ct);

        await Send(browser,new {type="ready",rate=realtime.SampleRate,duplex="realtime"},ct);
        var client=Read(browser,32768,disconnected);
        var upstream=realtime.Next(ct);
        var delta=new StringBuilder();
        var lastDelta=0L;
        var lastSound=Clock.GetTimestamp();
        var countdown=-1;
        var seq=0;
        var responseSeq=0;
        var hasSpeechSinceCommit=false;
        var responding=false;
        string? responseId=null;
        int discardedThrough=-1;
        var itemTurns=new Dictionary<string,int>();
        JsonObject? deferred=null;
        (JsonObject Message,int Seq,long At)? early=null;
        VoiceComposition? before=null;
        async Task Restart()
        {
            var old=upstream;
            await realtime.Restart(Seed(),ct);
            try{await old;}
            catch(Exception e) when(!ct.IsCancellationRequested && e is WebSocketException or ObjectDisposedException or OperationCanceledException)
            { /* Closed generation cannot produce more actions. */ }
            upstream=realtime.Next(ct);
            responding=false;responseId=null;delta.Clear();itemTurns.Clear();
        }
        var seenCalls=new HashSet<string>();

        (string? CallId,int Seq,string Topic,long At)? pendingReceipt=null;
        (string Text,int Seq,long At)? pendingTurn=null;
        async Task Settle(string? callId,bool ok,string message)
        {
            memory.Action(ok?"回执":"失败",message);
            if(callId!=null)await realtime.SendToolOutput(callId,CallContext.Safe(VoiceMap.Json(new {ok,d=message})),ct);
        }
        async Task Display(string text,int number)
        {
            var shown=string.Concat(text.EnumerateRunes().Take(80));
            await Send(browser,new {type="turn",seq=number,text=shown,missing=memory.MissingTranscript,display=memory.Offer(shown),
                preview=composition.Preview??memory.Expired,expired=memory.Expired!=null},ct);
        }
        async Task ClearPending(string reason)
        {
            pendingTurn=null;
            early=null;
            if(before!=null){composition=before;before=null;}
            if(pendingReceipt is {} pr)
            {
                pendingReceipt=null;
                await Settle(pr.CallId,false,reason);
            }
        }
        async Task DispatchCompose(string? callId,VoiceEdit edit,int targetSeq)
        {
            memory.Propose(edit);
            await Send(browser,new {type="compose",seq=targetSeq,missing=memory.MissingTranscript,edit=JsonSerializer.SerializeToElement(edit,JsonSerializerOptions.Web),manualOnly=true},ct);
            if(edit.Choices.Length>1)
                await Settle(callId,true,"已展示同名候选，请用户点选或说明序号");
            else
                pendingReceipt=(callId,targetSeq,edit.Choices[0].TopicId,Clock.GetTimestamp());
        }
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(1));
        var tick=timer.WaitForNextTickAsync(ct).AsTask();

        async Task<object> Navigate(VoiceNavigation nav)
        {
            var requestId=Guid.NewGuid().ToString("N");
            var deadline=Task.Delay(8000,ct);
            await Send(browser,new {type="navigate",requestId,topicId=nav.Id,view=nav.View,
                item=nav.Item==null?null:new {post=nav.Item.Post,key=nav.Item.Key,link=nav.Item.Link,name=nav.Item.Name}},ct);
            while(await Task.WhenAny(deadline,client)==client)
            {
                var ack=await client;
                if(ack==null || (string?)ack["type"]=="cancel")throw new OperationCanceledException();
                client=Read(browser,32768,disconnected);
                if((string?)ack["type"]!="navigated" || (string?)ack["requestId"]!=requestId)continue;
                if((bool?)ack["ready"]==true && (string?)ack["topicId"]==nav.Id)current=nav.Id;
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
            var done=deferred!=null?upstream:await Task.WhenAny(client,upstream,tick);
            if(done==tick)
            {
                await tick;
                tick=timer.WaitForNextTickAsync(ct).AsTask();
                if(early is {} waiting && Clock.GetElapsedTime(waiting.At).TotalSeconds>=6 ||
                    pendingTurn is {} held && Clock.GetElapsedTime(held.At).TotalSeconds>=6)
                {
                    discardedThrough=seq+1;
                    pendingTurn=null;early=null;
                    memory.Action("未确认","早到结果超时");
                }
                var body=composition.Preview;
                if(composition.Expire()){
                    memory.Retain(body);
                    await Send(browser,new {type="forgotten"},ct);
                }
                if(pendingReceipt is {} receipt && Clock.GetElapsedTime(receipt.At).TotalSeconds>=5)
                {
                    pendingReceipt=null;
                    if(before!=null){composition=before;before=null;}
                    await Settle(receipt.CallId,false,"未收到输入框落稿回执，请检查草稿");
                }
                var left=options.SilenceHangupSeconds-(int)Clock.GetElapsedTime(lastSound).TotalSeconds;
                if(left<=0)return new("cancelled","静音超时");
                if(left!=countdown && (left<=10 || countdown>=0)){
                    countdown=left<=10?left:-1;
                    await Send(browser,new {type="silence",seconds=countdown},ct);
                }
                continue;
            }
            if(done==client)
            {
                var input=await client;
                if(input==null)return browser.CloseStatus is WebSocketCloseStatus.NormalClosure or WebSocketCloseStatus.EndpointUnavailable?Cancelled:Error;
                if((string?)input["type"]=="cancel")return Cancelled;
                client=Read(browser,32768,disconnected);
                switch((string?)input["type"])
                {
                    case "audio":
                        var block=Convert.FromBase64String((string?)input["data"]??"");
                        if(block.Length is 0 or >16384 || block.Length%2!=0)return Error;
                        if(HasSound(block)){lastSound=Clock.GetTimestamp();hasSpeechSinceCommit=true;}
                        await realtime.AppendAudio(block,ct);
                        break;
                    case "reply":composition.ReplyPost=(string?)input["data"];break;
                    case "display":memory.Display((string?)input["data"]);break;
                    case "listen":
                        if(!responding && realtime.Rotate && pendingReceipt==null)await Restart();
                        hasSpeechSinceCommit=true;
                        break;
                    case "dismissPreview":
                        var inserted=(string?)input["data"]=="insert";
                        await ClearPending("待补已结束");
                        discardedThrough=Math.Max(discardedThrough,seq);
                        responding=false;responseId=null;delta.Clear();hasSpeechSinceCommit=false;
                        composition.Clear();composition.ReplyPost=null;
                        memory.DismissPreview(inserted);
                        await Send(browser,new {type="turn",text=CallContext.Dismissed(inserted),reset=true,
                            missing=memory.MissingTranscript},ct);
                        break;
                    case "changed":
                    case "forget":
                        early=null;pendingTurn=null;pendingReceipt=null;before=null;
                        composition.Clear();composition.ReplyPost=null;hasSpeechSinceCommit=false;
                        if((string?)input["type"]=="forget"){
                            memory.Dispose();refs=memory.Refs;
                            await Send(browser,new {type="turn",text="已清除记忆，保留草稿",missing=false,reset=true},ct);
                        }else{
                            current=(string?)input["topic"];memory.Scope(current);refs.ClearLookup();memory.TakePreview();
                            memory.Draft((bool?)input["empty"]==true?"手改已空":"手改或失焦，未提交");
                        }
                        await Restart();
                        break;
                    case "composed":
                        if(pendingReceipt is {} pr && (int?)input["seq"]==pr.Seq && (string?)input["data"]==pr.Topic)
                        {
                            current=pr.Topic;before=null;
                            if((bool?)input["filled"] is {} filled)composition.Filled=filled;
                            memory.Scope(current);memory.Draft("已落稿，未发送");
                            pendingReceipt=null;
                            await Settle(pr.CallId,true,"已填入草稿，须用户手动发送");
                        }
                        break;
                    case "undo":
                    case "choose":
                        var chooseSeq=(int?)input["seq"]??seq+1;
                        if(chooseSeq<=seq)break;
                        seq=chooseSeq;
                        hasSpeechSinceCommit=false;
                        responseSeq=seq;
                        await ClearPending("已改为手动选人");
                        memory.Begin(seq,current);
                        var op=(string?)input["type"]!;
                        memory.Action(op=="undo"?"撤销请求":"选择");
                        before=composition.Snapshot();
                        if(gateway.Compose(owner,new VoiceRequest(Operation:op,Ordinal:(string?)input["data"]),refs,composition,current,ct) is VoiceEdit chosen)
                            await DispatchCompose(null,chosen,seq);
                        else {before=null;await Display("操作已失效，请重新指定",seq);}
                        break;
                    case "discard":
                        hasSpeechSinceCommit=false;
                        await ClearPending("本轮语音已丢弃");
                        break;
                    case "interrupt":
                        memory.Interrupt();hasSpeechSinceCommit=false;
                        if(responding){responding=false;delta.Clear();await realtime.CancelResponse(ct);}
                        await ClearPending("已被新语音打断");
                        break;
                    case "navigated":break;
                    case "commit":
                        var nextSeq=(int?)input["seq"]??seq+1;
                        if(nextSeq<=seq)break;
                        seq=nextSeq;
                        hasSpeechSinceCommit=false;
                        memory.Begin(seq,current);
                        scene=VoiceTurn.SceneFacts(input["scene"] as JsonObject);
                        memory.User(null);
                        if(pendingReceipt!=null)await ClearPending("操作已被新一轮语音覆盖");
                        await realtime.Update(Seed(),ct);
                        if(seq<=discardedThrough){
                            await Display("本轮未确认，请重说",seq);
                        }else if(early is {} queued && queued.Seq==seq && Clock.GetElapsedTime(queued.At).TotalSeconds<6){
                            deferred=queued.Message;
                        }else if(pendingTurn is {} delayed && delayed.Seq==seq && Clock.GetElapsedTime(delayed.At).TotalSeconds<6){
                            await Display(delayed.Text,seq);
                        }else if(early!=null || pendingTurn!=null){
                            memory.Action("未确认");await Display("本轮未确认，请重说",seq);
                        }
                        early=null;pendingTurn=null;
                        break;
                    default:break;
                }
                continue;
            }
            var replay=deferred!=null;
            var msg=deferred??await upstream;
            deferred=null;
            if(!replay)upstream=realtime.Next(ct);
            var kind=(string?)msg["type"];
            if(kind=="input_audio_buffer.committed" && (string?)msg["item_id"] is {} itemId){
                itemTurns.TryAdd(itemId,hasSpeechSinceCommit?seq+1:seq);
                continue;
            }
            if(kind=="conversation.item.input_audio_transcription.completed"){
                if(itemTurns.Remove((string?)msg["item_id"]??"",out var original))
                    memory.User((string?)msg["transcript"],original);
                continue;
            }
            if(kind=="input_audio_buffer.speech_started")
            {
                lastSound=Clock.GetTimestamp();
                if(responding){responding=false;delta.Clear();await realtime.CancelResponse(ct);}
                continue;
            }
            if(kind=="response.created"){
                if(!hasSpeechSinceCommit && seq==0)continue;
                responding=true;responseSeq=hasSpeechSinceCommit?seq+1:seq;
                responseId=(string?)msg["response"]?["id"];delta.Clear();continue;
            }
            var incoming=(string?)msg["response_id"]??(string?)msg["response"]?["id"];
            if(!replay && (!responding || incoming!=responseId || responseSeq<seq || responseSeq<=discardedThrough ||
                hasSpeechSinceCommit && responseSeq==seq))continue;
            if(kind is "response.output_text.delta" or "response.output_audio_transcript.delta" or "response.text.delta" or "response.audio_transcript.delta")
            {
                var piece=(string?)msg["delta"];
                if(string.IsNullOrEmpty(piece))continue;
                if(delta.Length+piece.Length>32768)throw new WorkbenchError("语音回复过长，已停止");
                delta.Append(piece);
                var clean=DiagnosticText.EngineMessage(CallContext.Safe(delta.ToString())).Trim();
                if(responseSeq>0 && responseSeq==seq && !hasSpeechSinceCommit &&
                    clean.Length>0 && memory.ReceiptReply(clean)==null &&
                    Clock.GetElapsedTime(lastDelta)>=TimeSpan.FromMilliseconds(80))
                {
                    lastDelta=Clock.GetTimestamp();
                    await Send(browser,new {type="delta",seq=responseSeq,text=string.Concat(clean.EnumerateRunes().Take(80))},ct);
                }
                continue;
            }
            if(kind=="response.done")
            {
                responding=false;
                var text=DiagnosticText.EngineMessage(CallContext.Safe(delta.ToString())).Trim();
                delta.Clear();
                if(text.Length>0)
                {
                    text=memory.ReceiptReply(text)??text;
                    memory.Generated(text,responseSeq);
                    if(responseSeq>seq){
                        if(early==null)pendingTurn=(text,responseSeq,Clock.GetTimestamp());
                    }
                    else if(responseSeq==seq)await Display(text,seq);
                }
                continue;
            }
            if(kind=="response.function_call_arguments.done")
            {
                if(responseSeq>seq && !replay){
                    CallContext.Safe(VoiceMap.Json(msg));
                    early??=(msg,responseSeq,Clock.GetTimestamp());continue;
                }
                CallContext.Safe(VoiceMap.Json(msg));
                var callId=(string?)msg["call_id"]??"";
                var name=(string?)msg["name"]??"";
                var raw=(string?)msg["arguments"]??"";
                if(string.IsNullOrWhiteSpace(callId) || !seenCalls.Add(callId) || !VoiceTools.Valid(name,raw,out var args))
                {
                    await Settle(callId,false,"不支持此操作");
                    continue;
                }
                CallContext.Safe(VoiceMap.Json(args));
                if(args.Fresh=="yes"){memory.TakePreview();composition.Clear();}
                await Send(browser,new {type="stage",text=VoiceTools.Stage(name,args)},ct);
                if(name=="voice_hangup")return Cancelled;
                if(name=="voice_prepare_message")
                {
                    if(args.Operation=="forget"){
                        memory.Dispose();refs=memory.Refs;composition.Clear();composition.ReplyPost=null;
                        before=null;pendingReceipt=null;pendingTurn=null;early=null;
                        await Restart();
                        await Send(browser,new {type="turn",seq,text="已清除记忆，保留草稿",missing=false,reset=true},ct);
                        continue;
                    }
                    if(pendingReceipt!=null){await Settle(callId,false,"等待落稿回执");continue;}
                    before=composition.Snapshot();
                    if(memory.Expired!=null && VoiceComposition.Resumes(args))
                        composition.RestorePreview(memory.TakePreview()!);
                    if(args.Operation=="cancel")memory.TakePreview();
                    var editResult=gateway.Compose(owner,args,refs,composition,current,ct);
                    memory.Tool(name,args,editResult);
                    if(editResult is VoiceEdit edit)await DispatchCompose(callId,edit,seq);
                    else
                    {
                        before=null;
                        var prompt=editResult is VoicePrompt p?p.Message:((VoiceFailure)editResult).Message;
                        await Display(prompt,seq);
                        await Settle(callId,false,prompt);
                    }
                    continue;
                }
                var result=gateway.Call(owner,name,args,refs,mode,ct,current);
                memory.Tool(name,args,result);
                if(result is VoiceNavigation nav)
                {
                    var ack=await Navigate(nav);
                    if(ack is not VoiceFailure){composition.Clear();refs.ClearLookup();memory.Scope(current);}
                    await Settle(callId,ack is not VoiceFailure,ack is VoiceFailure f?f.Message:"已切换");
                    continue;
                }
                await realtime.SendToolOutput(callId,VoiceMap.Json(result),ct);
            }
        }
    }
}
