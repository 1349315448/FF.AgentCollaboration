using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Application;

internal sealed partial class VoiceSessionService
{
    private static async Task<End> Dictate(WebSocket browser,VoiceOptions options,Uri chat,
        VoiceDiagnostic diagnostic,CancellationToken disconnected,CancellationToken ct)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var asr=new VoiceTranscriber(options,chat,diagnostic);
        var token=limit.Token;
        var client=Read(browser,32768,disconnected);
        var opening=asr.Open(token);
        try
        {
            if(await Task.WhenAny(client,opening)==client)return Cancelled;
            await opening;
            await Send(browser,new {type="ready",rate=asr.Rate},token);
            var result=asr.Result(text=>Send(browser,new {type="partial",text},token),token);
            var bytes=0;
            var heard=false;
            limit.CancelAfter(TimeSpan.FromSeconds(options.SilenceHangupSeconds));
            while(await Task.WhenAny(client,result).WaitAsync(token)==client)
            {
                var frame=await client;
                if(frame==null || (string?)frame["type"]=="cancel")return Cancelled;
                client=Read(browser,32768,disconnected);
                if((string?)frame["type"]=="commit")
                {
                    if(!heard || bytes<asr.Rate*2*.12)return new("cancelled","未识别到语音");
                    limit.CancelAfter(TimeSpan.FromSeconds(10));
                    await asr.Commit(token);
                    if(await Task.WhenAny(client,result)==client)return Cancelled;
                    break;
                }
                if((string?)frame["type"]!="audio")throw new JsonException();
                var chunk=Convert.FromBase64String((string?)frame["data"]??"");
                if(chunk.Length is 0 or >16384 || chunk.Length%2!=0 || (bytes+=chunk.Length)>asr.Rate*2*60)
                    return new("cancelled","请分段听写");
                if(HasSound(chunk)){heard=true;limit.CancelAfter(TimeSpan.FromSeconds(options.SilenceHangupSeconds));}
                await asr.Append(chunk,token);
            }
            var text=await result;
            token.ThrowIfCancellationRequested();
            await Send(browser,new {type="transcript",text},token);
            return new("executed","听写完成");
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){return new("cancelled","听写超时，请重试");}
        finally{limit.Cancel();}
    }

    private static bool IsSendConfirmation(string? final)=>final!=null &&
        string.Concat(final.Where(c=>!char.IsWhiteSpace(c))).TrimEnd('。','！','!','.',',','，','、')=="确认发送";

    // The assistant captures 16 kHz, whereas OpenAI's transcription socket takes 24 kHz.
    private static byte[] AdaptCapture(byte[] pcm,int rate)
    {
        if(rate==VoiceProvider.Rate)return pcm;
        var output=new byte[pcm.Length/2*rate/VoiceProvider.Rate*2];
        for(int i=0;i<output.Length/2;i++)
        {
            int source=i*VoiceProvider.Rate/rate*2;
            output[i*2]=pcm[source];
            output[i*2+1]=pcm[source+1];
        }
        return output;
    }

    // Only stable, committed speech enters the text model. No per-frame completions.
    private static async Task<JsonObject> Recognize(VoiceOptions options,Uri chat,VoiceDiagnostic diagnostic,
        byte[] pcm,CancellationToken ct)
    {
        using var asr=new VoiceTranscriber(options,chat,diagnostic);
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        await asr.Open(limit.Token);
        var result=asr.Result(_=>Task.CompletedTask,limit.Token);
        foreach(var block in AdaptCapture(pcm,asr.Rate).Chunk(3200))await asr.Append(block,limit.Token);
        await asr.Commit(limit.Token);
        return new JsonObject {["text"]=await result};
    }
}
