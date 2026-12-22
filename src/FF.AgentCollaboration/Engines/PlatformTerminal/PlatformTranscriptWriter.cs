using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Engines;

internal sealed class PlatformTranscriptWriter
{
    private readonly PlatformTranscriptLog log=new();
    private readonly Channel<bool> changes=Channel.CreateBounded<bool>(new BoundedChannelOptions(1) {
        FullMode=BoundedChannelFullMode.DropOldest,SingleReader=true
    });
    private PlatformTranscriptEntry? current;
    private readonly Dictionary<string,long> toolStarts=[];
    private readonly Dictionary<string,PlatformToolStep> tools=[];
    private long nextId,thoughtStarted,thoughtMs;
    private long urgentRevision;
    private enum Break { None, Paragraph, FollowUp }
    private Break pendingBreak;
    private void Separate()
    {
        if (pendingBreak==Break.None && current?.Answer is { Length:>0 }) pendingBreak=Break.Paragraph;
    }
    internal long TurnId => current?.Id??0;

    internal void Begin(bool replay)
    {
        tools.Clear();
        pendingBreak=Break.None;
        toolStarts.Clear();
        thoughtStarted=thoughtMs=0;
        current=new(++nextId,"turn",InProgress:!replay,StartedAtUtc:replay?null:DateTimeOffset.UtcNow);
        Save(urgent:!replay);
    }

    internal void Reset() { current=null; log.Reset(); Signal(true); }

    internal void Marker(string kind,string text)
    {
        log.Update(new(++nextId,kind,Limit(text,kind=="error" ? PlatformTranscriptEntry.ErrorLimit : 400)));
        Signal(true);
    }

    internal void Input(PlatformTurnInput input) => Change(turn=>turn with {
        Input=BoundInput(input),Origin=turn.StartedAtUtc==null?null:new([],Private:input.ShortId==null,AwaitingReceipt:input.ShortId!=null)
    },true);

    // Retain full receipt ids independently of the twelve visible follow-ups. Never bind replay.
    internal void Origin(long id,string[] ids,bool pending=false,bool hide=false,bool initial=false)
    {
        var turn=current?.Id==id?current:log.Find(id);
        if (turn?.Origin is not { } previous) return;
        string[] all=[..previous.Ids,..ids];
        var next=turn with {Origin=new(all.Take(256).ToArray(),previous.Private || hide || all.Length>256,
            initial?previous.Pending:pending,!initial && previous.AwaitingReceipt)};
        if (current?.Id==id) current=next;
        log.Update(next);
        Signal(true);
    }

    internal void Steer(long id,PlatformTurnInput input)
    {
        var turn=current?.Id==id ? current : log.Read().Entries.FirstOrDefault(entry=>entry.Id==id);
        if (turn==null) return;
        var next=turn with {SteeredInputs=[..(turn.SteeredInputs??[]).TakeLast(11),BoundInput(input)]};
        if (current?.Id==id)
        {
            current=next;
            if (turn.Answer is { Length:>0 }) pendingBreak=Break.FollowUp;
        }
        log.Update(next);
        Signal(true);
    }

    internal void Thought(string text)
    {
        if (text.Length>0) Separate();
        if (thoughtStarted==0) thoughtStarted=Stopwatch.GetTimestamp();
        Change(turn=>{
            string tail=turn.ThoughtTail+text;
            return turn with {Thought=Append(turn.Thought,text,16000),ThoughtMs=ThinkingTime(),
                ThoughtTail=tail.Length>300?tail[^300..]:tail,ThoughtAfterAnswer=true};
        },output:text.Length>0);
    }

    internal void Answer(string text)
    {
        if (text.Length==0) return;
        EndThought();
        if (pendingBreak!=Break.None && current?.Answer is { Length:>0 } previous)
        {
            string gap=previous.EndsWith("\n\n",StringComparison.Ordinal) || previous.EndsWith("\r\n\r\n",StringComparison.Ordinal)
                ? "" : previous.EndsWith('\n') ? "\n" : "\n\n";
            if (pendingBreak==Break.FollowUp) gap+="---\n\n";
            text=gap+text.TrimStart('\r','\n');
            pendingBreak=Break.None;
        }
        Change(turn=>turn with {Answer=Append(turn.Answer,text,48000),ThoughtMs=thoughtMs,ThoughtAfterAnswer=false},output:true);
    }

    internal void Approval(string text)
    {
        Separate();
        Change(turn=>turn with {Approvals=[..(turn.Approvals??[]).TakeLast(15),Limit(text,600)]},true,output:true);
    }

    internal void ErrorNotice(PlatformTurnNotice notice) =>
        Change(turn=>turn with {
            Notices=[..(turn.Notices??[]).TakeLast(PlatformTranscriptEntry.NoticeLimit-1),notice],
            NoticesBeforeOutput=turn.Notices?.Length==PlatformTranscriptEntry.NoticeLimit
                ? Math.Max(0,turn.NoticesBeforeOutput-1) : turn.NoticesBeforeOutput
        },true);

    internal void Finish(string? error=null)
    {
        EndThought();
        Change(turn=>turn with {InProgress=false,ThoughtMs=thoughtMs,Error=error,ThoughtAfterAnswer=false,
            CompletedAtUtc=turn.CompletedAtUtc ?? (turn.StartedAtUtc!=null ? DateTimeOffset.UtcNow : null)},true);
    }

    internal void Tool(string? id,string name,string? status,string? kind,string? server,JsonNode? rawInput,string? input,string? output,Func<string,string> safe)
    {
        EndThought();
        Separate();
        id=Limit(id??"tool-"+tools.Count,128);
        var prior=tools.GetValueOrDefault(id);
        if (prior==null && tools.Count>=48)
        {
            var oldest=tools.Values.FirstOrDefault(tool=>tool.Status!="running") ?? tools.Values.First();
            tools.Remove(oldest.Id);
            toolStarts.Remove(oldest.Id);
        }
        if (prior==null) toolStarts[id]=Stopwatch.GetTimestamp();
        string state=status is "completed" or "failed" ? status : "running";
        var (category,target)=Classify(name,kind,server,rawInput);
        var next=new PlatformToolStep(id,Limit(prior!=null && name=="工具调用"?prior.Name:name,160),
            category=="other" && prior!=null ? prior.Category : category,
            Limit(target.Length>0 ? safe(target) : prior?.Target??"",180),
            Limit(input??prior?.Input??"",2000),Limit(output??prior?.Output??"",3000),state,
            state=="running" ? null : (long)Stopwatch.GetElapsedTime(toolStarts[id]).TotalMilliseconds);
        tools[id]=next;
        Change(turn=>turn with {Tools=tools.Values.ToArray(),ThoughtMs=thoughtMs},prior?.Status!=state,output:true);
    }

    private static (string Category,string Target) Classify(string name,string? kind,string? server,JsonNode? input)
    {
        string key=string.Concat((server+kind+name).Where(char.IsAsciiLetterOrDigit)).ToLowerInvariant();
        var source=input is JsonArray list ? list.FirstOrDefault() : input;
        string? Field(params string[] fields) => source is JsonObject obj ? fields.Select(field=>obj[field])
            .OfType<JsonValue>().Select(value=>value.TryGetValue<string>(out var text)?text:null).FirstOrDefault(text=>!string.IsNullOrWhiteSpace(text)) : null;
        string? path=Field("path","file_path","filePath","file","filename","directory");
        string target=path?.Replace('\\','/').TrimEnd('/').Split('/').LastOrDefault()??"";
        if (key.Contains("ffcollab") || key.Contains("sendtoagent") || name.StartsWith("kb_",StringComparison.OrdinalIgnoreCase))
            return ("collab",Field("target","command")??target);
        if (key.Contains("command") || key.Contains("exec") || key.Contains("bash") || key.Contains("shell") || key.Contains("terminal"))
            return ("command",(Field("command","cmd")??(input is JsonValue scalar && scalar.TryGetValue<string>(out var command)?command:null))?.Split('\n')[0]??"");
        if (new[]{"edit","write","create","patch","filechange","delete","replace"}.Any(key.Contains))
            return ("write",target);
        if (new[]{"read","view","search","grep","glob","list"}.Any(key.Contains) || key=="rg")
            return ("read",target.Length>0?target:Field("query","pattern")??"");
        return ("other",target);
    }

    private void Change(Func<PlatformTranscriptEntry,PlatformTranscriptEntry> change,bool urgent=false,bool output=false)
    {
        if (current==null) return;
        current=change(current);
        // Preserve the boundary even when several changes share a single transcript batch.
        if (output && current.Notices is {Length:var count} && current.NoticesBeforeOutput<count)
            current=current with {NoticesBeforeOutput=count};
        Save(urgent);
    }

    private void Save(bool urgent)
    {
        log.Update(current!);
        Signal(urgent);
    }

    private void Signal(bool urgent)
    {
        if (urgent) Volatile.Write(ref urgentRevision,log.Revision);
        changes.Writer.TryWrite(urgent);
    }

    internal async Task Publish(HttpClient client,CancellationToken ct)
    {
        long sent=-1;
        try
        {
            while (await changes.Reader.WaitToReadAsync(ct))
            {
                changes.Reader.TryRead(out bool urgent);
                if (!urgent && Volatile.Read(ref urgentRevision)<=sent)
                {
                    using var delay=CancellationTokenSource.CreateLinkedTokenSource(ct);
                    delay.CancelAfter(120);
                    try
                    {
                        while (await changes.Reader.WaitToReadAsync(delay.Token))
                            if (changes.Reader.TryRead(out urgent) && urgent) break;
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                }
                var batch=log.Read(sent);
                var origins=batch.Entries.Where(e=>e.Origin!=null).ToDictionary(e=>e.Id,e=>e.Origin!);
                if (origins.Count>0) batch=batch with {Origins=origins};
                if (batch.Revision==sent) continue;
                try
                {
                    using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(TimeSpan.FromSeconds(3));
                    using var response=await client.PostAsJsonAsync("platform-terminal/transcript",batch,deadline.Token);
                    if (response.StatusCode==HttpStatusCode.Forbidden) return;
                    if (response.IsSuccessStatusCode) { sent=batch.Revision; continue; }
                }
                catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or OperationCanceledException) { }
                await Task.Delay(300,ct);
                changes.Writer.TryWrite(true);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private long ThinkingTime() => thoughtMs+(thoughtStarted==0?0:(long)Stopwatch.GetElapsedTime(thoughtStarted).TotalMilliseconds);
    private void EndThought() { thoughtMs=ThinkingTime(); thoughtStarted=0; }
    private static PlatformTurnInput BoundInput(PlatformTurnInput input) => input with {
        Text=Limit(input.Text,12000),Sender=input.Sender==null?null:Limit(input.Sender,120),
        ShortId=input.ShortId is { Length:>=8 } id ? id[..8] : null
    };
    private static string Append(string? prior,string text,int max) =>
        prior?.Length>=max ? prior : Limit(prior+text,max);
    private static string Limit(string text,int max) => text.Length<=max?text:text[..(max-1)]+"…";
}
