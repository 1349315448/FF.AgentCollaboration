using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Transport;
using FF.AgentCollaboration.Protocols;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;

namespace FF.AgentCollaboration.Application;

internal sealed class RemoteDevices(WorkbenchStartup startup, SignalingSettings settings, PrivacyLock privacy,
    WorkbenchEvents events, IDataProtectionProvider protection, IConfiguration configuration,ILogger<RemoteDevices> logger) : BackgroundService
{
    private sealed record Device(Guid Room, byte[] Secret, string Signal, DateTimeOffset? Expires, string? Name = null,
        string? Kind = null, DateTimeOffset? Active = null);
    private sealed record Hello(string? Type,string? Name,string? Kind);
    private sealed record TransportOffer(string? Type,string? Offer,bool Switch,string? Reason,bool Compact=false);
    private sealed class Connection
    {
        internal readonly CancellationTokenSource Lifetime = new();
        private long lastSeen;
        internal DateTimeOffset? LastSeen => Volatile.Read(ref lastSeen) is > 0 and var value ? DateTimeOffset.FromUnixTimeSeconds(value) : null;
        internal void Touch() => Volatile.Write(ref lastSeen,DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        internal volatile bool Authenticated;
        internal volatile PortalDiagnostic? Diagnostic;
    }

    private readonly IDataProtector vault = protection.CreateProtector("FF.AgentCollaboration.RemoteDevice.v1");
    private readonly ConcurrentDictionary<Guid,Connection> connections = new();
    private readonly Lock gate = new();
    private readonly TaskCompletionSource<int> listener = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly byte[] bridgeToken=RandomNumberGenerator.GetBytes(32);
    internal string BridgeToken => Convert.ToHexString(bridgeToken);
    internal void Listening(int port) => listener.TrySetResult(port);

    internal bool AuthenticateBridge(string? token,Guid id)
    {
        if (token?.Length != 64 || !CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(token),Encoding.ASCII.GetBytes(BridgeToken))) return false;
        if(!connections.TryGetValue(id,out var connection) || !connection.Authenticated || connection.Lifetime.IsCancellationRequested) return false;
        connection.Touch();
        return true;
    }

    internal object List()
    {
        var records = Read().Where(item=>item.Value.Name != null);
        return new {devices=records.Select(item=>new {id=item.Value.Room,name=item.Value.Name,kind=item.Value.Kind,
            online=events.DeviceOnline(Scope(item.Value.Room)),lastActive=connections.GetValueOrDefault(item.Value.Room)?.LastSeen ?? item.Value.Active,
            transport=connections.GetValueOrDefault(item.Value.Room)?.Diagnostic?.Transport ?? "unknown",
            diagnostic=connections.GetValueOrDefault(item.Value.Room)?.Diagnostic}).ToArray()};
    }

    internal async Task<object> Issue(CancellationToken ct)
    {
        if (!privacy.Configured) throw new WorkbenchError("请先设置本机锁屏码");
        var (trust,issuer) = Signal();
        const string alphabet="0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        string code=new(RandomNumberGenerator.GetBytes(20).Select(value=>alphabet[value & 31]).ToArray());
        byte[] roomHash=SHA256.HashData(Encoding.ASCII.GetBytes("ff-portal-room-v1/"+code));
        var room=Guid.ParseExact(Convert.ToHexString(roomHash.AsSpan(0,16)),"N");
        var secret=SHA256.HashData(Encoding.ASCII.GetBytes("ff-portal-bind-v1/"+code));
        SignalingTrust.Connection? registered=await trust.OpenPortal(room,issuer,RemoteFrames.GuestHash(secret),ct);
        try
        {
            lock (gate)
            {
                ct.ThrowIfCancellationRequested();
                var (current,currentIssuer) = Signal();
                if (current.Identity != trust.Identity || current.ConnectAddress != trust.ConnectAddress || currentIssuer != issuer)
                    throw new WorkbenchError("信令设置已更改，请重新生成钥匙。", WorkbenchFailure.Conflict);

                using var db = new WorkbenchStore(startup.Root);
                var records=Read(db);
                var now=DateTimeOffset.UtcNow;
                foreach (var expired in records.Where(item=>item.Value.Expires <= now)) db.DeleteRemoteDevice(expired.Key);
                if (records.Count(item=>item.Value.Expires == null || item.Value.Expires > now) >= 24)
                    throw new WorkbenchError("设备与待绑定钥匙已达上限，请先吊销不用的设备");

                var device=new Device(room,secret,trust.Identity,now.AddMinutes(5));
                db.CreateRemoteDevice(room.ToString("N"),Protect(device));
                Start(room,trust,registered:registered);
                registered=null;
                var portal=new Uri(trust.Origin,"/portal");
                return new {format="ffkey-v1",portal=portal.AbsoluteUri,
                    code=string.Join('-',Enumerable.Range(0,4).Select(index=>code.Substring(index*5,5))),expiresAt=device.Expires};
            }
        }
        finally { registered?.Dispose(); }
    }

    internal void Disconnect(Guid id,bool revoke)
    {
        lock (gate)
        {
            if (revoke)
            {
                using var db = new WorkbenchStore(startup.Root);
                db.DeleteRemoteDevice(id.ToString("N"));
            }
            if (connections.TryGetValue(id,out var connection)) connection.Lifetime.Cancel();
            events.DisconnectDevice(Scope(id));
        }
    }

    private static string Scope(Guid room) => "device:" + room.ToString("N");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await startup.Ready.WaitAsync(stoppingToken);
        await listener.Task.WaitAsync(stoppingToken);
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            do
            {
                try
                {
                    var values = settings.Read().Values;
                    if (values.SigningKey != null && values.Trust() is { } trust)
                        foreach (var record in Read())
                            if (record.Value.Signal == trust.Identity && (record.Value.Expires == null || record.Value.Expires > DateTimeOffset.UtcNow))
                                Start(record.Value.Room,trust,stoppingToken);
                }
                catch (Exception error) when (error is WorkbenchError or Microsoft.Data.Sqlite.SqliteException)
                { logger.LogDebug("Could not poll remote devices: {ErrorType}",error.GetType().Name); }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        finally { foreach (var connection in connections.Values) connection.Lifetime.Cancel(); }
    }

    private void Start(Guid room,SignalingTrust trust,CancellationToken stoppingToken=default,SignalingTrust.Connection? registered=null)
    {
        // 已注册的新房间在发布钥匙前接管连接，轮询只能复用该连接。
        lock (gate)
        {
            var connection = new Connection();
            if (connections.TryAdd(room,connection)) _=Run(room,trust,connection,stoppingToken,registered);
            else
            {
                registered?.Dispose();
                connection.Lifetime.Dispose();
            }
        }
    }

    private async Task Run(Guid room,SignalingTrust trust,Connection connection,CancellationToken stopping,SignalingTrust.Connection? registered)
    {
        var traceId=Convert.ToHexString(RandomNumberGenerator.GetBytes(4));
        var started=System.Diagnostics.Stopwatch.StartNew();
        var progress=new RemoteWorkbenchProxy.LoadProgress();
        string reason="closed";
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(stopping,connection.Lifetime.Token);
        try
        {
            if (Find(room) is not { } saved || saved.Value.Expires <= DateTimeOffset.UtcNow) return;
            var (current,issuer)=Signal();
            if(current.Identity!=trust.Identity || saved.Value.Signal!=current.Identity) return;
            registered ??= await current.OpenPortal(room,issuer,RemoteFrames.GuestHash(saved.Value.Secret),lifetime.Token);
            var socket=registered.Socket;
            using var registration=lifetime.Token.Register(socket.Abort);
            using var wire = await RemoteFrames.Accept(socket,saved.Value.Secret,room,lifetime.Token);
            var hello=await wire.Receive<Hello>(lifetime.Token);
            if (hello.Type != "connect") return;
            string? next = null;
            if (saved.Value.Expires != null)
            {
                var name=WorkbenchInput.Text(hello.Name,"设备名称",80);
                if (hello.Kind is not ("phone" or "computer")) return;
                if (saved.Value.Expires <= DateTimeOffset.UtcNow) return;
                var device=saved.Value with { Secret=RandomNumberGenerator.GetBytes(32),Expires=null,Name=name,Kind=hello.Kind,Active=DateTimeOffset.UtcNow };
                using var db = new WorkbenchStore(startup.Root);
                if (!db.UpdateRemoteDevice(room.ToString("N"),saved.Encrypted,Protect(device))) return;
                next=$"{room:N}.{Convert.ToHexString(device.Secret)}";
            }
            if (next != null)
            {
                await wire.Send(new {type="connected",credential=next},lifetime.Token);
                using var claimed=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                claimed.CancelAfter(TimeSpan.FromSeconds(3));
                await wire.Receive<Hello>(claimed.Token);
                return;
            }
            connection.Touch();
            started.Restart();
            connection.Authenticated=true;
            privacy.LockForRemote();
            string? bridge=RtcTransport.Executable(configuration);
            IEnumerable<RtcIceServer> servers=settings.Read().Values.Servers;
            if (trust.PortalStunUrl(socket) is { } stun && !servers.Any(server=>server.Url==stun))
                servers=servers.Append(new RtcIceServer(stun,null,null));
            // Pion rejects a present but null username on anonymous STUN entries.
            var ice=servers.Select(server=>server.Username==null && server.Credential==null
                ? (object)new {urls=new[]{server.Url}}
                : new {urls=new[]{server.Url},username=server.Username,credential=server.Credential}).ToArray();
            if(bridge==null) Record(connection,new PortalDiagnostic(traceId,"init","unavailable"));
            await wire.Send(new {type="connected",rtc=bridge!=null,compact=true,iceServers=bridge==null?null:ice,diagnostic=connection.Diagnostic},lifetime.Token);
            using var rtc=bridge==null?null:await Negotiate(wire,bridge,ice,connection,traceId,lifetime.Token);
            var signal=rtc==null ? Task.CompletedTask : WatchSignal(socket,lifetime);
            using var stopWorker=rtc==null ? default : lifetime.Token.Register(rtc.Dispose);
            try { await RemoteWorkbenchProxy.Run(wire,await listener.Task,room,BridgeToken,progress,lifetime.Token); }
            finally
            {
                await lifetime.CancelAsync();
                await signal;
            }
        }
        catch (Exception error) when (error is WorkbenchError or IOException or CryptographicException or WebSocketException or
            JsonException or OperationCanceledException or HttpRequestException or Microsoft.Data.Sqlite.SqliteException or
            InvalidOperationException or KeyNotFoundException or FormatException)
        {
            reason=error.GetType().Name;
        }
        finally
        {
            if(connection.Authenticated)
            {
                var lastHttp=progress.Last;
                logger.LogInformation("Remote device stream closed: {TraceId} {LifetimeSeconds}s {Transport} {ErrorType} stage={Stage} status={Status} bytes={Bytes} elapsedMs={ElapsedMs}",
                    traceId,(long)started.Elapsed.TotalSeconds,connection.Diagnostic?.Transport??"unknown",reason,
                    lastHttp?.Stage??"other",lastHttp?.Status??0,lastHttp?.Bytes??0,lastHttp?.ElapsedMs??0);
            }
            registered?.Dispose();
            connection.Authenticated=false;
            if(connection.LastSeen is { } last)
            {
                try
                {
                    if(Find(room) is { } current)
                    {
                        using var db=new WorkbenchStore(startup.Root);
                        db.UpdateRemoteDevice(room.ToString("N"),current.Encrypted,Protect(current.Value with {Active=last}));
                    }
                }
                catch(Exception error) when(error is IOException or Microsoft.Data.Sqlite.SqliteException or CryptographicException)
                { logger.LogDebug("Device activity could not be saved: {ErrorType}",error.GetType().Name); }
            }
            connections.TryRemove(new KeyValuePair<Guid,Connection>(room,connection));
        }
    }

    // After upgrade the proxy reads RTC exclusively. Keep a single WebSocket receive
    // outstanding so ClientWebSocket handles Ping/Pong. No application frames are valid here.
    private static async Task WatchSignal(WebSocket socket,CancellationTokenSource lifetime)
    {
        try
        {
            var frame=await socket.ReceiveAsync(new byte[1].AsMemory(),lifetime.Token);
            if(frame.MessageType!=WebSocketMessageType.Close) throw new WebSocketException(WebSocketError.InvalidMessageType);
            throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
        }
        catch(Exception error) when(error is OperationCanceledException or WebSocketException or IOException)
        {
            if(lifetime.IsCancellationRequested)return;
            await lifetime.CancelAsync();
            throw;
        }
    }

    private void Record(Connection connection,PortalDiagnostic diagnostic)
    {
        connection.Diagnostic=diagnostic;
        logger.LogInformation("Portal negotiation {Diagnostic}",JsonSerializer.Serialize(diagnostic,RemoteFrames.Json));
    }

    private async Task<RtcWorker?> Negotiate(RemoteFrames wire,string executable,object ice,Connection connection,string traceId,CancellationToken ct)
    {
        var clock=System.Diagnostics.Stopwatch.StartNew();
        var diagnostic=new PortalDiagnostic(traceId,"offer","worker_error");
        RtcWorker? worker=null;
        bool upgraded=false,ready=false;
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            try
            {
                var offer=await wire.Receive<TransportOffer>(ct,limit.Token);
                if(offer is {Type:"transport", Offer.Length:>0 and <=32_000})
                {
                    long start=clock.ElapsedMilliseconds;
                    diagnostic=diagnostic with {Stage="answer"};
                    worker=new RtcWorker(executable);
                    await worker.Write(new {role="portal",offer=offer.Offer,iceServers=ice},limit.Token);
                    string? sdp=null;
                    // Keep enough time to complete the WSS selection even if the worker stalls before ICE.
                    using var answerLimit=CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
                    answerLimit.CancelAfter(TimeSpan.FromSeconds(7));
                    try
                    {
                        var answer=await worker.Read(answerLimit.Token);
                        diagnostic=diagnostic.Answer(answer,clock.ElapsedMilliseconds-start);
                        sdp=answer.TryGetProperty("sdp",out var description)?description.GetString():null;
                    }
                    catch(OperationCanceledException) when(!limit.IsCancellationRequested)
                    {
                        diagnostic=diagnostic with {Reason="answer_timeout",AnswerMs=clock.ElapsedMilliseconds-start};
                    }
                    catch(IOException)
                    {
                        diagnostic=diagnostic with {Reason="worker_error",AnswerMs=clock.ElapsedMilliseconds-start};
                    }
                    limit.Token.ThrowIfCancellationRequested();
                    await wire.Send(new {type="transport-answer",sdp},ct);
                    start=clock.ElapsedMilliseconds;
                    TransportOffer choice;
                    try { choice=await wire.Receive<TransportOffer>(ct,limit.Token); }
                    catch(OperationCanceledException) when(!ct.IsCancellationRequested)
                    {
                        diagnostic=diagnostic with {Stage="channel",ChannelMs=clock.ElapsedMilliseconds-start};
                        throw;
                    }
                    if(sdp!=null && offer.Compact && choice is {Type:"transport",Switch:true})
                    {
                        diagnostic=diagnostic with {Stage="channel",Reason="worker_error"};
                        var result=await worker.Read(limit.Token);
                        if(result.TryGetProperty("ready",out var flag) && flag.ValueKind==JsonValueKind.True)
                        {
                            diagnostic=diagnostic.Selected(result);
                            ready=true;
                        }
                    }
                    else if(sdp!=null) diagnostic=diagnostic.Fallback(choice.Reason);
                    diagnostic=diagnostic with {ChannelMs=clock.ElapsedMilliseconds-start};
                }
                else diagnostic=diagnostic.Fallback(offer.Reason);
            }
            catch(Exception error) when (!ct.IsCancellationRequested && error is IOException or JsonException or InvalidOperationException or
                System.ComponentModel.Win32Exception or OperationCanceledException or KeyNotFoundException)
            {
                diagnostic=diagnostic with {Reason=limit.IsCancellationRequested ?
                    diagnostic.Stage switch {"offer"=>"offer_timeout","answer"=>"answer_timeout",_=>"channel_timeout"} : "worker_error"};
                ready=false;
            }
            diagnostic=diagnostic with {TotalMs=clock.ElapsedMilliseconds};
            Record(connection,diagnostic);
            await wire.Send(new {type="transport-ready",rtc=ready,diagnostic},ct);
            if(!ready)return null;
            wire.Upgrade(worker!);
            upgraded=true;
            return worker;
        }
        finally { if(!upgraded)worker?.Dispose(); }
    }

    private (SignalingTrust Trust,string Issuer) Signal()
    {
        var values=settings.Read().Values;
        return values.Trust() is { } trust && values.SigningKey is { } secret ? (trust,secret) :
            throw new WorkbenchError("请先配置远程信令服务器和签发密钥");
    }

    private string Protect(Device value) => vault.Protect(JsonSerializer.Serialize(value,RemoteFrames.Json));

    private (string Key,string Encrypted,Device Value)? Find(Guid room) =>
        Read().Where(item=>item.Value.Room==room).Select(item=>((string,string,Device)?)item).FirstOrDefault();

    private List<(string Key,string Encrypted,Device Value)> Read(WorkbenchStore? existing = null)
    {
        using var owned = existing == null ? new WorkbenchStore(startup.Root) : null;
        var values=new List<(string,string,Device)>();
        foreach (var (key,encrypted) in (existing ?? owned!).RemoteDevices())
        {
            try
            {
                if(JsonSerializer.Deserialize<Device>(vault.Unprotect(encrypted),RemoteFrames.Json) is { } device)
                    values.Add((key,encrypted,device));
            }
            catch (Exception error) when (error is CryptographicException or JsonException)
            { logger.LogDebug("Could not read a saved remote device: {ErrorType}",error.GetType().Name); }
        }
        return values;
    }
}
