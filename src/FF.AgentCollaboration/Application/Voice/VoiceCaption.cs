using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Application;

// Stream only when this turn already needs ASR. The relay is the sole browser writer.
// Coalesce provisional text in one slot and never pass it to tools or confirmation.
internal sealed class VoiceCaption : IDisposable
{
    private VoiceTranscriber? stream;
    private CancellationTokenSource? lifetime;
    private Task<string>? result;
    private string? latest;
    internal bool Active=>stream!=null;

    internal async Task Start(VoiceOptions options,Uri endpoint,VoiceDiagnostic diagnostic,CancellationToken ct)
    {
        lifetime=CancellationTokenSource.CreateLinkedTokenSource(ct);
        stream=new VoiceTranscriber(options,endpoint,diagnostic);
        await stream.Open(lifetime.Token);
        var source=stream;
        result=stream.Result(text=>{
            if(source==stream)Interlocked.Exchange(ref latest,text);
            return Task.CompletedTask;
        },lifetime.Token);
    }
    internal async Task<string?> Append(byte[] pcm)
    {
        if(result!.IsCompleted)await result;
        await stream!.Append(pcm,lifetime!.Token);
        return Interlocked.Exchange(ref latest,null);
    }
    internal int Rate=>stream!.Rate;
    internal async Task<JsonObject> Complete()
    {
        var final=result!;
        lifetime!.CancelAfter(TimeSpan.FromSeconds(25));
        await stream!.Commit(lifetime.Token);
        return new JsonObject {["text"]=await final};
    }
    public void Dispose()
    {
        lifetime?.Cancel();
        stream?.Dispose();
        lifetime?.Dispose();
        if(result!=null)_=result.ContinueWith(t=>_ = t.Exception,TaskContinuationOptions.OnlyOnFaulted);
        stream=null;result=null;lifetime=null;latest=null;
    }
}
