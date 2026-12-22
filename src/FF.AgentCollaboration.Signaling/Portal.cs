using System.Collections.Concurrent;
using System.Globalization;
using System.Net.WebSockets;

namespace FF.AgentCollaboration.Signaling;

// 远程主控与 Agent 联邦使用不同的房间。信令只转发二进制帧。
internal sealed class Portal(byte[] issuer, Uri origin, StunBindingService stun, CancellationToken stopping)
{
    private sealed class Room(byte[] guestHash)
    {
        internal byte[] GuestHash { get; } = guestHash;
        internal TaskCompletionSource<WebSocket> Guest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly ConcurrentDictionary<Guid, Room> rooms = new();

    internal void Map(WebApplication app)
    {
        Asset(app,"/portal","index.html","text/html; charset=utf-8");
        Asset(app,"/portal/client.js","client.js","text/javascript; charset=utf-8");
        Asset(app,"/portal/proxy.js","proxy.js","text/javascript; charset=utf-8");
        Asset(app,"/portal/bridge.js","bridge.js","text/javascript; charset=utf-8");
        PortalUi.Map(app,origin);
        Asset(app,"/portal/worker.js","worker.js","text/javascript; charset=utf-8");
        Asset(app,"/portal/portal.css","portal.css","text/css; charset=utf-8");
        Asset(app,"/portal/manifest.webmanifest","manifest.webmanifest","application/manifest+json");
        Asset(app,"/portal/platform-mark.svg","platform-mark.svg","image/svg+xml");
        app.MapGet("/portal/app",()=>Results.StatusCode(401));
        app.MapFallback("/api/{**denied}",()=>Results.StatusCode(401));
        app.MapMethods("/api/portal/{id:guid}/host", [HttpMethods.Get, HttpMethods.Connect], Host);
        app.MapMethods("/api/portal/{id:guid}/guest", [HttpMethods.Get, HttpMethods.Connect], Guest);
    }

    private static void Asset(WebApplication app,string path,string name,string mime) => app.MapGet(path,(HttpContext context)=>
    {
        context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; connect-src 'self' wss:; frame-ancestors 'self'; object-src 'none'; base-uri 'none'; form-action 'none'";
        context.Response.Headers["X-Content-Type-Options"]="nosniff";
        context.Response.Headers["Referrer-Policy"]="no-referrer";
        if(name=="worker.js") context.Response.Headers["Service-Worker-Allowed"]="/portal";
        var source=typeof(Portal).Assembly.GetManifestResourceStream("FF.AgentCollaboration.Signaling.PortalAssets."+name);
        return source==null?Results.NotFound():Results.Stream(source,mime);
    });

    private async Task Host(Guid id, HttpContext context)
    {
        var request = context.Request;
        string guestHash = request.Headers["X-FF-Guest-Hash"].ToString();
        if (!context.WebSockets.IsWebSocketRequest || request.Headers.ContainsKey("Origin") ||
            !InvitationRooms.Matches(issuer,request.Headers["X-Lx-Service-Key"].ToString()) ||
            !InvitationRooms.IsToken(guestHash))
        { context.Response.StatusCode = 403; return; }

        var room = new Room(Convert.FromHexString(guestHash));
        if (rooms.Count >= 256 || !rooms.TryAdd(id,room))
        { context.Response.StatusCode = 409; return; }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted,stopping);
        try
        {
            context.Response.Headers["X-FF-Stun-Port"]=(stun.Available ? stun.Port : 0).ToString(CultureInfo.InvariantCulture);
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var guest = await room.Guest.Task.WaitAsync(TimeSpan.FromMinutes(3),lifetime.Token);
            var upstream = Forward(socket,guest,lifetime.Token);
            var downstream = Forward(guest,socket,lifetime.Token);
            await Task.WhenAny(upstream,downstream);
            await lifetime.CancelAsync();
            await Task.WhenAll(upstream,downstream);
        }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException or WebSocketException) { }
        finally
        {
            rooms.TryRemove(new KeyValuePair<Guid,Room>(id,room));
            room.Closed.TrySetResult();
        }
    }

    private async Task Guest(Guid id, HttpContext context)
    {
        var protocols = context.WebSockets.WebSocketRequestedProtocols;
        if (!context.WebSockets.IsWebSocketRequest || context.Request.Headers.Origin != origin.GetLeftPart(UriPartial.Authority) ||
            protocols.Count != 2 || protocols[0] != "ff-portal-v1" || !rooms.TryGetValue(id,out var room) ||
            !InvitationRooms.Matches(room.GuestHash,protocols[1]))
        { context.Response.StatusCode = 403; return; }
        if (room.Guest.Task.IsCompleted)
        { context.Response.StatusCode = 409; return; }
        using var socket = await context.WebSockets.AcceptWebSocketAsync("ff-portal-v1");
        if (!room.Guest.TrySetResult(socket)) return;
        try { await room.Closed.Task.WaitAsync(context.RequestAborted); }
        catch (OperationCanceledException) { }
    }

    private static async Task Forward(WebSocket source, WebSocket target, CancellationToken ct)
    {
        byte[] buffer = new byte[16 * 1024];
        int size = 0;
        while (true)
        {
            var frame = await source.ReceiveAsync(buffer.AsMemory(),ct);
            size += frame.Count;
            if (frame.MessageType != WebSocketMessageType.Binary || size > 128 * 1024) return;
            await target.SendAsync(buffer.AsMemory(0,frame.Count),WebSocketMessageType.Binary,frame.EndOfMessage,ct);
            if (frame.EndOfMessage) size = 0;
        }
    }
}
