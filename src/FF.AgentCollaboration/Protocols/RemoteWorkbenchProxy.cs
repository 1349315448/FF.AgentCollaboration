using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Threading.Channels;

namespace FF.AgentCollaboration.Protocols;

internal static class RemoteWorkbenchProxy
{
    private const int Block = 10 * 1024;
    private const int UploadBlock = 32 * 1024; // Existing worker and terminal input contract.
    private static readonly HttpClient Client = new(new SocketsHttpHandler
        {UseProxy=false,AllowAutoRedirect=false,UseCookies=false}) {Timeout = Timeout.InfiniteTimeSpan};
    private static readonly string[] RequestHeaders = ["content-type","range","if-none-match","x-ff-view","x-ff-page"];
    private static readonly HashSet<string> ResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
        {"Content-Type","Content-Disposition","Content-Range","Accept-Ranges","Cache-Control","ETag","Last-Modified",
            "Content-Security-Policy","X-Content-Type-Options"};

    private sealed record Frame(string? Type,int Id,string? Path,string? Method,Dictionary<string,string>? Headers,
        byte[]? Data,bool Binary = false,bool Body = false);

    private sealed class Exchange
    {
        private readonly CancellationTokenSource lifetime;
        private readonly Lock gate = new();
        private bool completed;
        internal readonly Channel<Frame> Input = Channel.CreateBounded<Frame>(16);
        internal CancellationToken Token { get; }
        internal Task? Task;

        internal Exchange(CancellationToken parent)
        {
            lifetime=CancellationTokenSource.CreateLinkedTokenSource(parent);
            Token=lifetime.Token;
        }

        internal void Cancel() { lock(gate) if(!completed)lifetime.Cancel(); }
        internal void Complete()
        {
            lock(gate)
            {
                completed=true;
                lifetime.Dispose();
            }
        }
    }

    // One observation per request. Never retain the URI, headers or response body.
    internal sealed class LoadProgress
    {
        internal sealed class Transfer(string stage)
        {
            private readonly long start=System.Diagnostics.Stopwatch.GetTimestamp();
            internal string Stage { get; }=stage;
            internal long ElapsedMs => (long)System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            internal int Status;
            internal long Bytes;
        }

        internal volatile Transfer? Last;
        internal Transfer Begin(string path)
        {
            var stage=path switch
            {
                "/" => "root",
                "/api/page" => "page",
                "/api/events" => "events",
                "/api/state" => "state",
                _ when path.StartsWith("/assets/",StringComparison.Ordinal) => "asset",
                _ when path.StartsWith("/vendor/",StringComparison.Ordinal) => "vendor",
                _ when path.StartsWith("/api/topics/",StringComparison.Ordinal) &&
                    path.EndsWith("/chat",StringComparison.Ordinal) => "chat",
                _ => "other"
            };
            return Last=new Transfer(stage);
        }
    }

    internal static async Task Run(RemoteFrames wire,int port,Guid room,string proof,LoadProgress progress,CancellationToken ct)
    {
        var streams=new ConcurrentDictionary<int,Exchange>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame=await wire.Receive<Frame>(ct);
                if (frame.Type=="transport-ping")
                {
                    await wire.Send(new {type="transport-pong"},ct);
                    continue;
                }
                if (frame.Type is "request" or "socket")
                {
                    if (frame.Id <= 0 || streams.Count >= 48 || streams.ContainsKey(frame.Id) ||
                        !Uri.TryCreate($"http://127.0.0.1:{port}",UriKind.Absolute,out var origin) || !Address(origin,frame.Path,out var uri))
                        throw new IOException("远程请求无效");
                    if(frame.Headers?.Keys.Contains("X-FF-Window-Grant",StringComparer.OrdinalIgnoreCase)==true)
                    {
                        await wire.Send(new {type="response",id=frame.Id,status=403},ct);
                        await wire.Send(new {type="end",id=frame.Id},ct);
                        continue;
                    }
                    var exchange=new Exchange(ct);
                    streams[frame.Id]=exchange;
                    exchange.Task=Process(wire,frame,uri!,room,proof,exchange,streams,progress);
                }
                else if (streams.TryGetValue(frame.Id,out var exchange))
                {
                    if (frame.Type=="cancel") exchange.Cancel();
                    else if (frame.Type=="end") exchange.Input.Writer.TryComplete();
                    else if (frame.Type=="data" && frame.Data is {Length:<=UploadBlock})
                    {
                        try { await exchange.Input.Writer.WriteAsync(frame,exchange.Token); }
                        catch (Exception error) when (error is OperationCanceledException or ChannelClosedException) { }
                    }
                }
            }
        }
        finally
        {
            var pending=streams.Values.ToArray();
            foreach (var exchange in pending) exchange.Cancel();
            await Task.WhenAll(pending.Select(exchange=>exchange.Task ?? Task.CompletedTask));
        }
    }

    private static async Task Process(RemoteFrames wire,Frame frame,Uri uri,Guid room,string proof,Exchange exchange,
        ConcurrentDictionary<int,Exchange> streams,LoadProgress progress)
    {
        var ct=exchange.Token;
        try
        {
            if(frame.Type=="socket") await Socket(wire,frame.Id,uri,room,proof,exchange,ct);
            else await Request(wire,frame,uri,room,proof,exchange,progress,ct);
        }
        catch (Exception error) when (error is OperationCanceledException or WebSocketException or HttpRequestException or
            IOException or ArgumentException or InvalidOperationException)
        {
            if(!ct.IsCancellationRequested)
            {
                try { await wire.Send(new {type="error",id=frame.Id},ct); }
                catch (Exception sendError) when (sendError is OperationCanceledException or WebSocketException or IOException) { }
            }
        }
        finally
        {
            exchange.Input.Writer.TryComplete();
            streams.TryRemove(frame.Id,out _);
            exchange.Complete();
        }
    }

    private static bool Address(Uri origin,string? path,out Uri? address)
    {
        address=null;
        return path is {Length:>=1 and <=4096} && path[0]=='/' &&
            !path.StartsWith("//",StringComparison.Ordinal) && !path.Contains('\\') && !path.Contains('#') &&
            Uri.TryCreate(origin,path,out address) && address.Host==origin.Host && address.Port==origin.Port &&
            address.Scheme==origin.Scheme;
    }

    private static async Task Request(RemoteFrames wire,Frame frame,Uri uri,Guid room,string proof,Exchange exchange,LoadProgress progress,CancellationToken ct)
    {
        if(frame.Method is not ("GET" or "HEAD" or "POST" or "PUT" or "DELETE" or "PATCH")) throw new IOException("远程方法无效");
        var transfer=progress.Begin(uri.AbsolutePath);
        using var request=new HttpRequestMessage(new HttpMethod(frame.Method),uri);
        request.Headers.Add("X-FF-Remote-Token",proof);
        request.Headers.Add("X-FF-Remote-Device",room.ToString("N"));
        if(frame.Body) request.Content=new RequestBody(exchange,ct);
        if(frame.Headers!=null)
            foreach(var (key,value) in frame.Headers)
            {
                if(value.Length>8192 || value.Any(char.IsControl) || !RequestHeaders.Contains(key,StringComparer.OrdinalIgnoreCase)) continue;
                if(key.Equals("content-type",StringComparison.OrdinalIgnoreCase)) request.Content?.Headers.TryAddWithoutValidation(key,value);
                else request.Headers.TryAddWithoutValidation(key,value);
            }
        using var response=await Client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
        transfer.Status=(int)response.StatusCode;
        progress.Last=transfer;
        var headers=response.Headers.Concat(response.Content.Headers).Where(header=>ResponseHeaders.Contains(header.Key))
            .ToDictionary(header=>header.Key,header=>string.Join(", ",header.Value),StringComparer.OrdinalIgnoreCase);
        var staticBytes=uri.AbsolutePath.StartsWith("/assets/",StringComparison.Ordinal) ||
            uri.AbsolutePath.StartsWith("/vendor/",StringComparison.Ordinal) ? response.Content.Headers.ContentLength : null;
        await wire.Send(new {type="response",id=frame.Id,status=(int)response.StatusCode,headers,staticBytes},ct);
        await using var body=await response.Content.ReadAsStreamAsync(ct);
        byte[] buffer=new byte[Block];
        int count;
        while ((count=await body.ReadAsync(buffer.AsMemory(),ct)) != 0)
        {
            await wire.Send(new {type="data",id=frame.Id,data=buffer[..count]},ct);
            transfer.Bytes+=count;
            progress.Last=transfer;
        }
        await wire.Send(new {type="end",id=frame.Id},ct);
    }

    private sealed class RequestBody(Exchange exchange,CancellationToken ct) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length=0; return false; }
        protected override async Task SerializeToStreamAsync(Stream stream,TransportContext? context)
        {
            long total=0;
            await foreach (var frame in exchange.Input.Reader.ReadAllAsync(ct))
            {
                total+=frame.Data!.Length;
                if(total > 401L*1024*1024) throw new IOException("远程上传文件过大");
                await stream.WriteAsync(frame.Data.AsMemory(),ct);
            }
        }
    }

    private static async Task Socket(RemoteFrames wire,int id,Uri uri,Guid room,string proof,Exchange exchange,CancellationToken ct)
    {
        using var socket=new ClientWebSocket();
        socket.Options.SetRequestHeader("X-FF-Remote-Device",room.ToString("N"));
        socket.Options.SetRequestHeader("X-FF-Remote-Token",proof);
        await socket.ConnectAsync(new UriBuilder(uri) {Scheme="ws"}.Uri,ct);
        await wire.Send(new {type="open",id},ct);
        var write=WriteSocket(socket,exchange,ct);
        var read=ReadSocket(socket,wire,id,ct);
        try { await await Task.WhenAny(read,write); }
        finally
        {
            if(!ct.IsCancellationRequested) await wire.Send(new {type="end",id},ct);
            exchange.Cancel();
            try { await Task.WhenAll(read,write); }
            catch (Exception error) when(error is OperationCanceledException or WebSocketException) { }
        }
    }

    private static async Task WriteSocket(ClientWebSocket socket,Exchange exchange,CancellationToken ct)
    {
        await foreach(var frame in exchange.Input.Reader.ReadAllAsync(ct))
            await socket.SendAsync(frame.Data!.AsMemory(),frame.Binary?WebSocketMessageType.Binary:WebSocketMessageType.Text,true,ct);
    }

    private static async Task ReadSocket(ClientWebSocket socket,RemoteFrames wire,int id,CancellationToken ct)
    {
        var buffer=new byte[Block];
        using var message=new MemoryStream();
        while (true)
        {
            var frame=await socket.ReceiveAsync(buffer.AsMemory(),ct);
            if(frame.MessageType==WebSocketMessageType.Close) return;
            message.Write(buffer,0,frame.Count);
            if(message.Length>64*1024) throw new IOException("终端帧超过远程连接上限");
            if(!frame.EndOfMessage) continue;
            // Preserve the logical WS boundary. The Portal worker fragments the encrypted packet.
            await wire.Send(new {type="socket-data",id,data=message.ToArray(),binary=frame.MessageType==WebSocketMessageType.Binary},ct);
            message.SetLength(0);
        }
    }
}
