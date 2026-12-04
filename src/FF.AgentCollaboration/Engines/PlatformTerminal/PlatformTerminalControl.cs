using System.IO.Pipes;
using System.Text.Json;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Engines;

internal sealed record PlatformChange(string Action,string? Value=null,string? Model=null,string? Effort=null,string? Id=null,bool Automatic=false);
internal sealed record PlatformReply(bool Ok,string? Error=null);

internal static class PlatformTerminalControl
{
    internal const string Variable="FF_PLATFORM_CONTROL";
    internal static async Task Send(string name,PlatformChange change,CancellationToken ct)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        using var pipe=new NamedPipeClientStream(".",name,PipeDirection.InOut,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(2500,timeout.Token);
            using var writer=new StreamWriter(pipe,leaveOpen:true){AutoFlush=true};
            using var reader=new StreamReader(pipe,leaveOpen:true);
            await writer.WriteLineAsync(JsonSerializer.Serialize(change).AsMemory(),timeout.Token);
            string? line=await reader.ReadLineAsync(timeout.Token);
            var reply=line==null ? null : JsonSerializer.Deserialize<PlatformReply>(line);
            if (reply?.Ok!=true) throw new WorkbenchError(reply?.Error ?? "平台终端已断开，请刷新会话状态",WorkbenchFailure.Conflict);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is TimeoutException or IOException or OperationCanceledException)
        { throw new WorkbenchError("平台终端未就绪或响应超时，请刷新会话状态",WorkbenchFailure.Unavailable); }
    }

    internal static async Task Listen(string name,Func<PlatformChange,Task> apply,CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            var pipe=new NamedPipeServerStream(name,PipeDirection.InOut,NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.WaitForConnectionAsync(stopping);
                _=Handle(pipe,apply,stopping);
            }
            catch (IOException) { pipe.Dispose(); }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { pipe.Dispose(); return; }
        }
    }

    private static async Task Handle(NamedPipeServerStream pipe,Func<PlatformChange,Task> apply,CancellationToken stopping)
    {
        using (pipe)
        {
            try
            {
                using var reader=new StreamReader(pipe,leaveOpen:true);
                using var writer=new StreamWriter(pipe,leaveOpen:true){AutoFlush=true};
                var line=await reader.ReadLineAsync(stopping);
                if (line==null) return;
                PlatformReply reply;
                try
                {
                    var change=JsonSerializer.Deserialize<PlatformChange>(line) ?? throw new WorkbenchError("无效的终端操作");
                    await apply(change);
                    reply=new(true);
                }
                catch (WorkbenchError ex) { reply=new(false,ex.Message); }
                catch (Exception ex) when (!stopping.IsCancellationRequested && ex is EngineRpcError or IOException or JsonException or OperationCanceledException or Microsoft.Data.Sqlite.SqliteException)
                { reply=new(false,"引擎未确认修改，请刷新当前配置"); }
                await writer.WriteLineAsync(JsonSerializer.Serialize(reply).AsMemory(),stopping);
            }
            catch (IOException) { }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
        }
    }
}
