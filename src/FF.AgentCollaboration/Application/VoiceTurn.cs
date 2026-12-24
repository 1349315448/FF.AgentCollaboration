using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Shared;

namespace FF.AgentCollaboration.Application;

internal sealed record VoiceResult(string? Text=null,VoiceDraft? Draft=null,bool Hangup=false);

// One user utterance. Only clarification candidates survive to the next turn, never audio.
internal sealed class VoiceTurn(VoiceGateway gateway,VoiceScope owner,VoiceOptions options,VoiceProvider provider,
    Uri url,VoiceDiagnostic diagnostic,string mode,string? topic,string view)
{
    private string? current=topic;
    private string? clarification;

    internal async Task<VoiceResult> Execute(byte[] audio,Func<string,Task> stage,
        Func<VoiceNavigation,Task<object>> navigate,Func<Task<JsonObject>,Task<JsonObject>> wait,CancellationToken ct)
    {
        var refs=new VoiceRefs();
        var overview=gateway.Initial(owner,refs,current,view,ct);
        var instructions=VoiceProvider.Instructions(overview,options);
        if(clarification!=null)instructions+=" 上轮重名候选仅供本轮消歧："+clarification;
        clarification=null;
        var messages=new List<object>{new {role="system",content=instructions},provider.Input(audio)};
        var seen=new HashSet<string>();
        for(int step=0;step<6;step++)
        {
            ct.ThrowIfCancellationRequested();
            var answer=await wait(provider.Complete(url,messages,ct));
            ct.ThrowIfCancellationRequested();
            if(answer["tool_calls"] is not JsonArray {Count:>0} calls)
            {
                var text=DiagnosticText.EngineMessage((string?)answer["content"]??"").Trim();
                return new(text.Length==0?"未识别":string.Concat(text.EnumerateRunes().Take(80)));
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
                await stage(VoiceTools.Stage(name,args));
                var result=gateway.Call(owner,name,args,refs,mode,ct,current);
                if(result is VoiceNavigation nav)
                {
                    diagnostic.Stage="navigation";
                    var ack=await navigate(nav);
                    if(ack is VoiceFailure)return new("未确认，请检查当前界面");
                    current=nav.Id;
                    await stage(nav.View==null?"已切 "+string.Concat(nav.Label.EnumerateRunes().Take(6)):"已打开");
                    return new();
                }
                if(result is VoiceDraft draft)return new(Draft:draft);
                if(result is VoiceFailure failure)
                {
                    if(failure.Reason=="ambiguous_target"){
                        var names=failure.Candidates.Select(x=>JsonSerializer.SerializeToElement(x))
                            .Select(x=>string.Join("·",new[]{"pn","tn","n"}.Where(k=>x.TryGetProperty(k,out _)).Select(k=>x.GetProperty(k).GetString())));
                        clarification=string.Join("、",names);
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
