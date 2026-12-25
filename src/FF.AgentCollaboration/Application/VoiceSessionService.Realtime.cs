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
        var refs=new VoiceRefs();
        var composition=new VoiceComposition(mode=="continuous");
        var current=topicId;
        var activeView=view;
        var instructions=VoiceProvider.Instructions(gateway.Initial(owner,refs,current,activeView,ct),options);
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
        var seenCalls=new HashSet<string>();
        (string CallId,VoiceEdit Edit,long At)? pendingTool=null;
        (string CallId,int Seq,long At)? pendingReceipt=null;
        (string Text,long At)? pendingTurn=null;
        async Task Settle(string callId,bool ok,string message)=>
            await realtime.SendToolOutput(callId,VoiceMap.Json(new {ok,d=message}),ct);
        async Task ClearPending(string reason)
        {
            pendingTurn=null;
            if(pendingTool is {} held)
            {
                pendingTool=null;
                await Settle(held.CallId,false,reason);
            }
            if(pendingReceipt is {} pr)
            {
                pendingReceipt=null;
                await Settle(pr.CallId,false,reason);
            }
        }
        async Task DispatchCompose(string callId,VoiceEdit edit,int targetSeq)
        {
            await Send(browser,new {type="compose",seq=targetSeq,edit=JsonSerializer.SerializeToElement(edit,JsonSerializerOptions.Web),manualOnly=true},ct);
            if(edit.Choices.Length>1)
                await Settle(callId,true,"已展示同名候选，请用户点选或说明序号");
            else
                pendingReceipt=(callId,targetSeq,Clock.GetTimestamp());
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
            var done=await Task.WhenAny(client,upstream,tick);
            if(done==tick)
            {
                await tick;
                tick=timer.WaitForNextTickAsync(ct).AsTask();
                if(pendingTool is {} waiting && Clock.GetElapsedTime(waiting.At).TotalSeconds>=6)
                {
                    pendingTool=null;
                    await Settle(waiting.CallId,false,"未收到本轮语音提交，未写入草稿");
                }
                if(pendingReceipt is {} receipt && Clock.GetElapsedTime(receipt.At).TotalSeconds>=5)
                {
                    pendingReceipt=null;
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
                    case "composed":
                        current=(string?)input["data"]??current;
                        if((bool?)input["filled"] is {} filled)composition.Filled=filled;
                        if(pendingReceipt is {} pr && (int?)input["seq"]==pr.Seq)
                        {
                            pendingReceipt=null;
                            await Settle(pr.CallId,true,"已填入草稿，须用户手动发送");
                        }
                        break;
                    case "choose":
                        var chooseSeq=(int?)input["seq"]??seq+1;
                        if(chooseSeq<=seq)break;
                        seq=chooseSeq;
                        hasSpeechSinceCommit=false;
                        responseSeq=seq;
                        await ClearPending("已改为手动选人");
                        if(gateway.Compose(owner,new VoiceRequest(Operation:"choose",Ordinal:(string?)input["data"]??""),new(),composition,current,ct) is VoiceEdit chosen)
                            await Send(browser,new {type="compose",seq,edit=JsonSerializer.SerializeToElement(chosen,JsonSerializerOptions.Web),manualOnly=true},ct);
                        else await Send(browser,new {type="turn",seq,text="候选已失效，请重新指定"},ct);
                        break;
                    case "discard":
                        pendingTurn=null;
                        if(pendingTool is {} discarded)
                        {
                            pendingTool=null;
                            await Settle(discarded.CallId,false,"本轮语音已丢弃，未写入草稿");
                        }
                        break;
                    case "interrupt":
                        if(responding){responding=false;delta.Clear();await realtime.CancelResponse(ct);}
                        await ClearPending("已被新语音打断");
                        break;
                    case "navigated":break;
                    case "commit":
                        var nextSeq=(int?)input["seq"]??seq+1;
                        if(nextSeq<=seq)break;
                        seq=nextSeq;
                        hasSpeechSinceCommit=false;
                        responseSeq=seq;
                        if(pendingReceipt is {} oldReceipt && oldReceipt.Seq<seq)
                        {
                            pendingReceipt=null;
                            await Settle(oldReceipt.CallId,false,"操作已被新一轮语音覆盖");
                        }
                        if(pendingTool is {} queued)
                        {
                            pendingTool=null;
                            pendingTurn=null;
                            await DispatchCompose(queued.CallId,queued.Edit,seq);
                        }
                        else if(pendingTurn is {} delayed && Clock.GetElapsedTime(delayed.At).TotalSeconds<6)
                        {
                            pendingTurn=null;
                            await Send(browser,new {type="turn",seq,text=delayed.Text},ct);
                        }
                        else pendingTurn=null;
                        break;
                    default:break;
                }
                continue;
            }
            var msg=await upstream;
            upstream=realtime.Next(ct);
            var kind=(string?)msg["type"];
            if(kind=="input_audio_buffer.speech_started")
            {
                lastSound=Clock.GetTimestamp();
                if(responding){responding=false;delta.Clear();await realtime.CancelResponse(ct);}
                continue;
            }
            if(kind=="response.created"){responding=true;responseSeq=seq;delta.Clear();continue;}
            if(kind is "response.output_text.delta" or "response.output_audio_transcript.delta" or "response.text.delta" or "response.audio_transcript.delta")
            {
                var piece=(string?)msg["delta"];
                if(string.IsNullOrEmpty(piece) || delta.Length>240)continue;
                delta.Append(piece);
                var clean=DiagnosticText.EngineMessage(delta.ToString()).Trim();
                if(responseSeq>0 && responseSeq==seq && !hasSpeechSinceCommit &&
                    clean.Length>0 && !clean.Contains("已发送",StringComparison.Ordinal) &&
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
                var text=DiagnosticText.EngineMessage(delta.ToString()).Trim();
                delta.Clear();
                if(text.Length>0 && !text.Contains("已发送",StringComparison.Ordinal))
                {
                    var clipped=string.Concat(text.EnumerateRunes().Take(80));
                    if(seq==0 || hasSpeechSinceCommit)
                    {
                        if(pendingTool==null)pendingTurn=(clipped,Clock.GetTimestamp());
                    }
                    else if(responseSeq==seq)
                        await Send(browser,new {type="turn",seq=responseSeq,text=clipped},ct);
                }
                continue;
            }
            if(kind=="response.function_call_arguments.done")
            {
                var callId=(string?)msg["call_id"]??"";
                var name=(string?)msg["name"]??"";
                var raw=(string?)msg["arguments"]??"";
                if(string.IsNullOrWhiteSpace(callId) || !seenCalls.Add(callId) || !VoiceTools.Valid(name,raw,out var args))
                {
                    await Settle(callId,false,"不支持此操作");
                    continue;
                }
                if(args.Fresh=="yes")composition.Clear();
                await Send(browser,new {type="stage",text=VoiceTools.Stage(name,args)},ct);
                if(name=="voice_hangup")return Cancelled;
                if(name=="voice_prepare_message")
                {
                    var editResult=gateway.Compose(owner,args,refs,composition,current,ct);
                    if(editResult is VoiceEdit edit)
                    {
                        if(seq==0 || hasSpeechSinceCommit)
                        {
                            if(pendingTool is {} prev)await Settle(prev.CallId,false,"已替换为新的草稿请求");
                            pendingTool=(callId,edit,Clock.GetTimestamp());
                            pendingTurn=null;
                        }
                        else
                        {
                            await DispatchCompose(callId,edit,seq);
                        }
                    }
                    else
                    {
                        var prompt=editResult is VoicePrompt p?p.Message:((VoiceFailure)editResult).Message;
                        await Settle(callId,false,prompt);
                    }
                    continue;
                }
                var result=gateway.Call(owner,name,args,refs,mode,ct,current);
                if(result is VoiceNavigation nav)
                {
                    var ack=await Navigate(nav);
                    await Settle(callId,ack is not VoiceFailure,ack is VoiceFailure f?f.Message:"已切换");
                    continue;
                }
                await realtime.SendToolOutput(callId,VoiceMap.Json(result),ct);
            }
        }
    }
}
