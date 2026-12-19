using System.Runtime.CompilerServices;

namespace FF.AgentCollaboration.Domain;

internal sealed record PlatformTurnInput(string Text, string? Sender=null, string? ShortId=null, int Attachments=0, bool HasDocument=false);
internal sealed record TurnOrigin(string[] Ids,bool Private=false,bool Pending=false,bool AwaitingReceipt=false);
internal sealed record PlatformToolStep(string Id,string Name,string Category,string Target,string Input,string Output,string Status,long? ElapsedMs=null);
internal sealed record PlatformTurnNotice(string Text,bool WillRetry);
internal sealed record PlatformTranscriptEntry(long Id,string Kind,string? Text=null,PlatformTurnInput? Input=null,
    PlatformTurnInput[]? SteeredInputs=null,string? Thought=null,long ThoughtMs=0,PlatformToolStep[]? Tools=null,
    string[]? Approvals=null,string? Answer=null,bool InProgress=false,string? Error=null,string? ThoughtTail=null,
    PlatformTurnNotice[]? Notices=null,bool ThoughtAfterAnswer=false,int NoticesBeforeOutput=0,DateTimeOffset? StartedAtUtc=null,DateTimeOffset? CompletedAtUtc=null)
{
    internal const int ErrorLimit=2048;
    internal const int NoticeLimit=6;
    [System.Text.Json.Serialization.JsonIgnore]
    internal TurnOrigin? Origin {get;set;}
    // Host-only, validated for this exact set of inputs. Never trust a previous list read.
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool ChatVisible {get;set;}
}
internal sealed record PlatformTranscriptBatch(long Revision,long FirstId,bool Reset,PlatformTranscriptEntry[] Entries,
    Dictionary<long,TurnOrigin>? Origins=null);

// A reader catches up from the current ring. It never queues a separate copy for a slow browser.
internal sealed class PlatformTranscriptLog
{
    private readonly object gate=new();
    private readonly SortedDictionary<long,(long Revision,PlatformTranscriptEntry Entry)> entries=[];
    private TaskCompletionSource<bool> changed=Signal();
    private long revision,resetAt;
    private bool closed;
    internal long Revision { get { lock (gate) return revision; } }
    internal bool HasInProgress { get { lock (gate) return entries.Values.Any(e => e.Entry.InProgress); } }
    internal PlatformTranscriptEntry? Find(long id) { lock(gate) return entries.GetValueOrDefault(id).Entry; }
    internal DateTimeOffset? ActiveTurnStartedAtUtc { get { lock (gate) return entries.Values.LastOrDefault(e => e.Entry.InProgress).Entry?.StartedAtUtc; } }

    private static TaskCompletionSource<bool> Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal void Update(PlatformTranscriptEntry entry)
    {
        lock (gate)
        {
            entries[entry.Id]=(++revision,entry);
            Trim();
            Notify();
        }
    }

    internal void Reset()
    {
        lock (gate)
        {
            entries.Clear();
            resetAt=++revision;
            Notify();
        }
    }

    internal bool Apply(PlatformTranscriptBatch batch)
    {
        lock (gate)
        {
            if (closed || batch.Revision<=revision) return false;
            if (batch.Reset) { entries.Clear(); resetAt=batch.Revision; }
            foreach (long id in entries.Keys.TakeWhile(id=>id<batch.FirstId).ToArray()) entries.Remove(id);
            foreach (var entry in batch.Entries) entries[entry.Id]=(batch.Revision,entry);
            revision=batch.Revision;
            Trim();
            Notify();
            return true;
        }
    }

    internal PlatformTranscriptBatch Read(long after=-1)
    {
        lock (gate)
        {
            bool reset=after<resetAt || after>revision;
            return new(revision,entries.Count==0 ? 0 : entries.First().Key,reset,
                entries.Values.Where(value=>reset || value.Revision>after).Select(value=>value.Entry).ToArray());
        }
    }

    internal async IAsyncEnumerable<PlatformTranscriptBatch> Watch([EnumeratorCancellation] CancellationToken ct)
    {
        long after=-1;
        while (!ct.IsCancellationRequested)
        {
            PlatformTranscriptBatch? next;
            Task pending;
            lock (gate)
            {
                if (closed) yield break;
                next=after!=revision ? Read(after) : null;
                pending=changed.Task;
            }
            if (next!=null)
            {
                after=next.Revision;
                yield return next;
            }
            else await pending.WaitAsync(ct);
        }
    }

    internal void Close()
    {
        lock (gate) { closed=true; changed.TrySetResult(true); }
    }

    private void Notify()
    {
        changed.TrySetResult(true);
        changed=Signal();
    }

    private void Trim()
    {
        var oldest=entries.Values.Reverse().Where(value=>value.Entry.Kind=="turn").Skip(39).FirstOrDefault().Entry;
        if (oldest!=null)
            foreach (long id in entries.Keys.TakeWhile(id=>id<oldest.Id).ToArray()) entries.Remove(id);
        while (entries.Count>80) entries.Remove(entries.First().Key);
    }
}
