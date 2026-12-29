using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Shared;

namespace FF.AgentCollaboration.Application;

internal sealed record VoiceResult(string? Text=null,VoiceEdit? Edit=null,bool Hangup=false,bool ResetDraft=false,string? Fallback=null);

// One user utterance. Keep only in-call clarification and composition state across turns, never audio.
internal sealed class VoiceTurn(VoiceGateway gateway,VoiceScope owner,VoiceOptions options,VoiceProvider provider,
    Uri url,VoiceDiagnostic diagnostic,string mode,string? topic,string view)
{
    internal CallContext Memory {get;}=new(TimeProvider.System);
    private string? current=topic;
    private VoiceComposition composition=new(mode=="continuous");
    // One live draft is independent of the six completed activities.
    private sealed record Closed(string Kind,string Result,long Time,(string Topic,string Member)? Target);
    private Queue<Closed> history=new();
    internal object[] History=>history.Select(x=>(object)new {kind=x.Kind,result=x.Result,time=x.Time}).ToArray();
    internal string? Preview=>composition.Preview??Memory.Expired;
    internal int Candidates=>composition.Count;
    internal bool ManualOnly {get;private set;}
    internal int Calls {get;private set;}
    internal int InputBytes {get;private set;}
    internal int Recognitions {get;private set;}
    private string scene="";
    private string activeView=view;
    internal void Scene(JsonObject? data)
    {
        if(data!=null)activeView=(bool?)data["chat"]==true?"chat":"terminal";
        scene=SceneFacts(data);
    }
    internal static string SceneFacts(JsonObject? data)
    {
        return data==null?"":VoiceMap.Json(new {
            chat=(bool?)data["chat"],modal=(bool?)data["modal"],foreground=(bool?)data["foreground"],
            focus=(bool?)data["focus"],addressed=(bool?)data["addressed"],selection=(bool?)data["selection"],
            attachments=(bool?)data["attachments"],reply=(bool?)data["reply"],busy=(bool?)data["busy"],
            edits=Math.Clamp((int?)data["edits"]??0,0,5)});
    }
    private void Close(string kind,string result,(string,string)? target=null)
    {
        if(mode!="continuous")return;
        if(history.Count==6)history.Dequeue();
        history.Enqueue(new(kind,result,DateTimeOffset.UtcNow.ToUnixTimeSeconds(),target));
    }
    // Proposed changes stay private until this turn has a result. Records are immutable.
    internal VoiceTurn Snapshot()
    {
        var copy=(VoiceTurn)MemberwiseClone();
        copy.composition=composition.Snapshot();
        copy.history=new(history);
        return copy;
    }
    internal void Forget(){FinishDraft();history.Clear();Memory.Dispose();}
    internal void DismissPreview(bool inserted)
    {
        FinishDraft();
        Memory.DismissPreview(inserted);
    }
    internal void Changed(string? group,bool empty){
        current=group;
        FinishDraft();history.Clear();Memory.Scope(group);
        Memory.Refs.ClearLookup();Memory.TakePreview();
        Memory.Draft(empty?"手改已空":"手改或失焦，未提交");ManualOnly=true;
    }
    internal void FinishDraft(){Reset();ReplyTo(null);}
    private void Reset()
    {
        composition.Clear();
        ManualOnly=false;
    }
    internal bool Expire()
    {
        var body=composition.Preview;
        if(!composition.Expire())return false;
        Memory.Retain(body);
        Close("拟稿","已过期");
        Reset();
        return true;
    }
    private VoiceResult Local(string op,CancellationToken ct)
    {
        if(op=="forget"){Forget();return new("已清除记忆，保留草稿",ResetDraft:true);}
        if(op=="hold")return new("已暂停，草稿保留");
        if(op=="cancel"){Memory.TakePreview();Close("拟稿","已停止");Reset();return new("已取消",ResetDraft:true);}
        if(op=="recent"){
            var last=history.Reverse().Where(h=>h.Target!=null).Select(h=>h.Target!.Value).Distinct().Take(1);
            var currentTo=composition.Target;
            if(currentTo!=null)last=last.Prepend((currentTo.TopicId,currentTo.Id)).Distinct();
            ManualOnly=true;
            return Presented(gateway.Recall(owner,last.ToArray(),composition,ct));
        }
        return Presented(gateway.Compose(owner,new VoiceRequest(Operation:op),new(),composition,current,ct));
    }
    internal VoiceResult Undo(CancellationToken ct)=>Local("undo",ct);
    private VoiceResult Presented(object result)
    {
        if(result is VoiceEdit edit){
            return new(Edit:edit);
        }
        if(result is VoicePrompt prompt){
            if(prompt.Code is "cancelled" or "expired")Reset();
            return new(prompt.Message,ResetDraft:prompt.Code is "cancelled" or "expired");
        }
        return new(((VoiceFailure)result).Message);
    }
    internal void ReplyTo(string? post)=>composition.ReplyPost=post;
    internal void Composed(string topicId,bool? filled){
        current=topicId;
        if(filled.HasValue)composition.Filled=filled.Value;
    }
    internal VoiceResult Pick(string index,CancellationToken ct)=>Presented(gateway.Compose(owner,
        new VoiceRequest(Operation:"choose",Ordinal:index),new(),composition,current,ct));

    internal async Task<VoiceResult> Execute(byte[] audio,Func<string,Task> stage,
        Func<VoiceNavigation,Task<object>> navigate,Func<Task<JsonObject>,Task<JsonObject>> wait,CancellationToken ct,
        string? transcript,Func<Task<string?>>? transcribe,string? earlier,Func<string,Task>? onDelta=null)
    {
        Calls=InputBytes=0;
        Recognitions=transcript==null?0:1;
        async Task<string?> Final(){
            if(transcript==null && transcribe!=null){
                Recognitions++;
                transcript=await transcribe();
                if(transcript!=null)Memory.User(transcript);
                transcribe=null;
            }
            return transcript;
        }
        Memory.User(transcript);
        var refs=Memory.Refs;
        var overview=gateway.Initial(owner,refs,current,activeView,ct);
        var instructions=VoiceProvider.Instructions(CallContext.Safe(overview),options);
        if(mode=="continuous")instructions+=Memory.Prompt(scene,composition.Context,transcript);
        if(earlier!=null)instructions+=" 语音包含上段未完成的指令和后续补充。以最后明示的收件人为准，明确改发时保留新正文，补一句时保留完整前文与补充。不要执行旧指令。";
        var messages=new List<object>{new {role="system",content=instructions},transcript==null?provider.Input(audio):new {role="user",content=transcript}};
        var recovering=false;
        var seen=new HashSet<string>();
        for(int step=0;step<6;step++)
        {
            ct.ThrowIfCancellationRequested();
            Calls++;
            InputBytes+=JsonSerializer.SerializeToUtf8Bytes(messages,JsonSerializerOptions.Web).Length;
            var answer=await wait(provider.Complete(url,messages,ct,onDelta==null?null:async text=>{
                var clean=DiagnosticText.EngineMessage(CallContext.Safe(text)).Trim();
                if(clean.Length>0 && Memory.ReceiptReply(clean)==null)
                    await onDelta(string.Concat(clean.EnumerateRunes().Take(80)));
            }));
            ct.ThrowIfCancellationRequested();
            CallContext.Safe(VoiceMap.Json(answer));
            if(Expire())return new("已超时，请重新指定",ResetDraft:true);
            if(answer["tool_calls"] is not JsonArray {Count:>0} calls)
            {
                var text=DiagnosticText.EngineMessage((string?)answer["content"]??"").Trim();
                var receipt=Memory.ReceiptReply(text);
                if(receipt!=null){
                    Memory.Generated(receipt);
                    return new(receipt);
                }
                if(text.Length>0)Memory.Generated(text);
                // A question isn't a draft. Recover only from this utterance's final ASR,
                // never from the assistant's prose. Do not replay tools during recovery.
                if(recovering)return new("未记下完整正文，请重说");
                if(mode=="continuous" && !composition.Waiting && step==0 &&
                    (text.EndsWith('？') || text.EndsWith('?')))
                {
                    transcript=await Final();
                    if(string.IsNullOrWhiteSpace(transcript))return new("未记下正文，请重说");
                    messages=[new {role="system",content=instructions+" 仅在终稿明确拟稿时用write。保留完整正文、前置条件和否定语，收件范围及人名用原文，无法确定则不调工具。"},
                        new {role="user",content=transcript}];
                    recovering=true;
                    continue;
                }
                if(text.Length==0 || text=="未识别")return new("未识别");
                if(step>0)Close("查询","完成",refs.LastMember);

                var note=mode=="continuous" && !composition.Waiting && step==0
                    ?"（未保存正文，如需发消息请说明收件人和完整正文）":"";
                return new(string.Concat(text.EnumerateRunes().Take(80-note.Length))+note);
            }
            if(calls.Count>8)throw new JsonException();
            messages.Add(new {role="assistant",tool_calls=calls});
            foreach(var call in calls)
            {
                diagnostic.Stage="tool";
                var name=(string?)call?["function"]?["name"]??"";
                var raw=(string?)call?["function"]?["arguments"]??"";
                var id=(string?)call?["id"];
                if(string.IsNullOrWhiteSpace(id)||!seen.Add(id)||!VoiceTools.Valid(name,raw,out var args))
                    return new("不支持此操作");
                if(calls.Count!=1 && name is not ("voice_map_overview" or "voice_map_agents" or "voice_alerts"))
                    return new("请一次指定一个操作");
                if(recovering && (name!="voice_prepare_message" || args.Operation is not (null or "write") ||
                    args.Body==null || args.Ordinal!=null))
                    return new("未记下完整正文，请重说");
                CallContext.Safe(VoiceMap.Json(args));
                if(args.Fresh=="yes"){Memory.TakePreview();Close("拟稿","另起");Reset();}
                if(composition.Waiting && name=="voice_switch_topic")
                {
                    name="voice_prepare_message";
                    args=args with {Operation="refine"};
                }
                await stage(VoiceTools.Stage(name,args));
                if(name=="voice_prepare_message")
                {
                    if(args.Operation is "hold" or "forget" or "recent" or "cancel")return Local(args.Operation,ct);
                    if(Memory.Expired!=null && VoiceComposition.Resumes(args)){
                        composition.RestorePreview(Memory.TakePreview()!);ManualOnly=true;
                    }
                    var verify=mode=="continuous" && args.Body!=null && args.Operation!="edit";
                    var final=verify?await Final():null;
                    if(verify && string.IsNullOrWhiteSpace(final) || args.Operation is "edit" or "revise" or "clear")
                        ManualOnly=true;
                    var draft=gateway.Compose(owner,args,refs,composition,current,ct,final,earlier,out var verified);
                    Memory.Tool(name,args,draft);
                    if(verify && !verified || args.AgentRef!=null && refs.Manual.Contains(args.AgentRef))ManualOnly=true;
                    if(recovering && (composition.Waiting || draft is VoiceEdit))ManualOnly=true;
                    return Presented(draft);
                }
                if(name=="voice_map_agents" && args.AgentName is "他" or "她" or "对方" && composition.Target is {} who &&
                    args.TopicRef==null && args.ProjectRef==null && args.AgentRef==null && args.ProjectName==null && args.TopicName==null){
                    gateway.CheckRecipient(owner,who);
                    args=args with {ProjectName=who.Project,TopicName=who.Topic,AgentName=who.Name};
                }
                var result=gateway.Call(owner,name,args,refs,mode,ct,current);
                Memory.Tool(name,args,result);
                if(result is VoiceNavigation nav)
                {
                    Reset();
                    diagnostic.Stage="navigation";
                    var ack=await navigate(nav);
                    Memory.Action(ack is VoiceFailure?"导航失败":"已打开",nav.Ref);
                    if(ack is VoiceFailure)return new("未确认，请检查当前界面");
                    Memory.Scope(nav.Id);Memory.Refs.ClearLookup();Memory.TakePreview();Memory.Draft("切组，未提交");
                    current=nav.Id;
                    Close("导航","已打开");
                    await stage(nav.View==null?"已切 "+string.Concat(nav.Label.EnumerateRunes().Take(6)):"已打开");
                    return new();
                }
                if(result is VoiceFailure failure)
                {
                    if(failure.Reason=="ambiguous_target"){
                        var names=failure.Candidates.Select(x=>JsonSerializer.SerializeToElement(x))
                            .Select(x=>string.Join("·",new[]{"pn","tn","n"}.Where(k=>x.TryGetProperty(k,out _)).Select(k=>x.GetProperty(k).GetString())));
                        var clarification=string.Join("、",names);

                        return new("有重名，请指定项目或全名："+string.Concat(clarification.EnumerateRunes().Take(60)));
                    }
                    return new(!owner.Local && args.Action=="folder"?"仅限主电脑":failure.Message);
                }
                if(name=="voice_hangup")return new(Hangup:true);
                messages.Add(new {role="tool",tool_call_id=id,content=VoiceMap.Json(result)});
            }
        }
        return new("查询范围过大，请指定小组");
    }
}
