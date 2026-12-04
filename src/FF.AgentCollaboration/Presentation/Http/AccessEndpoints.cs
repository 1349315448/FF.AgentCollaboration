using FF.AgentCollaboration.Application;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace FF.AgentCollaboration.Presentation.Http;

internal static class AccessEndpoints
{
    private sealed record PrivacyCode(string? Code);

    internal static void Map(WebApplication app)
    {
        var routes = app.MapGroup("/api/access");
        routes.MapGet("/privacy", (HttpContext context, WorkbenchEvents events, PrivacyLock privacy) =>
            new { locked = events.LocalLocked, remote = WorkbenchHost.IsBoundRemote(context), configured = privacy.Configured,
                others=WorkbenchHost.IsBoundRemote(context)?events.OtherRemoteDevicesOnline(WorkbenchHost.DeviceScope(context)):0 });
        routes.MapPut("/privacy/code", (PrivacyCode input, HttpContext context, PrivacyLock privacy) =>
        {
            if (!WorkbenchHost.IsPhysicalLocalPage(context)) return Results.StatusCode(403);
            privacy.SetCode(input.Code);
            return Results.NoContent();
        });
        routes.MapPost("/privacy/unlock", (PrivacyCode input, HttpContext context, PrivacyLock privacy) =>
        {
            if (!WorkbenchHost.IsPhysicalLocalPage(context)) return Results.StatusCode(403);
            return privacy.UnlockWithCode(input.Code) ? Results.NoContent() :
                Results.Json(new {error="锁屏码不正确或尝试过于频繁"},statusCode:403);
        });
        routes.MapPost("/privacy/remote-unlock", (HttpContext context, PrivacyLock privacy) =>
        {
            if (!WorkbenchHost.IsBoundRemote(context) || !WorkbenchHost.IsFullControlPage(context)) return Results.StatusCode(403);
            privacy.Unlock();
            return Results.NoContent();
        });
        routes.MapPost("/privacy/cli-unlock", (HttpContext context, PrivacyLock privacy) =>
        {
            if (!WorkbenchHost.IsLocalCliAction(context,"unlock")) return Results.StatusCode(403);
            privacy.Unlock();
            return Results.NoContent();
        });
        routes.MapPut("/privacy/cli-code", (PrivacyCode input,HttpContext context,PrivacyLock privacy) =>
        {
            if (!WorkbenchHost.IsLocalCliAction(context,"set-code")) return Results.StatusCode(403);
            privacy.SetCode(input.Code);
            return Results.NoContent();
        });
        routes.MapGet("/devices", (HttpContext context,RemoteDevices devices) =>
            WorkbenchHost.IsLoopback(context) ? Results.Ok(devices.List()) : Results.StatusCode(403));
        routes.MapPost("/devices/key", (HttpContext context,RemoteDevices devices) =>
            WorkbenchHost.IsFullControlPage(context) ? Results.Ok(devices.Issue()) : Results.StatusCode(403));
        routes.MapPost("/devices/cli-key", (HttpContext context,RemoteDevices devices) =>
            WorkbenchHost.IsLocalCliAction(context,"issue-key") ? Results.Ok(devices.Issue()) : Results.StatusCode(403));
        routes.MapDelete("/devices/{id:guid}", (Guid id,bool? revoke,HttpContext context,RemoteDevices devices) =>
        {
            if(!WorkbenchHost.IsFullControlPage(context)) return Results.StatusCode(403);
            devices.Disconnect(id,revoke==true);
            return Results.NoContent();
        });
    }

    internal static bool AllowedWhileLocked(PathString path) =>
        path == "/api/page" || path == "/api/events" || path == "/api/events/wake" ||
        path == "/api/access/privacy" || path == "/api/access/privacy/unlock" || path == "/api/access/privacy/cli-unlock" ||
        path.StartsWithSegments("/api/agent");
}
