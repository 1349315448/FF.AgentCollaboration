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
            new { locked = events.LocalLocked, remote = WorkbenchAccess.IsBoundRemote(context), configured = privacy.Configured,
                others=WorkbenchAccess.IsBoundRemote(context)?events.OtherRemoteDevicesOnline(WorkbenchAccess.DeviceScope(context)):0 });
        routes.MapPut("/privacy/code", (PrivacyCode input,PrivacyLock privacy) =>
        {
            privacy.SetCode(input.Code);
            return Results.NoContent();
        }).RequirePhysicalLocalPage();
        routes.MapPost("/privacy/unlock", (PrivacyCode input,PrivacyLock privacy) =>
            privacy.UnlockWithCode(input.Code) ? Results.NoContent() :
                Results.Json(new {error="锁屏码不正确或尝试过于频繁"},statusCode:403))
            .RequirePhysicalLocalPage();
        routes.MapPost("/privacy/remote-unlock", (PrivacyLock privacy) =>
        {
            privacy.Unlock();
            return Results.NoContent();
        }).RequireBoundRemotePage();
        routes.MapPost("/privacy/cli-unlock", (PrivacyLock privacy) =>
        {
            privacy.Unlock();
            return Results.NoContent();
        }).RequireLocalCliAction("unlock");
        routes.MapPut("/privacy/cli-code", (PrivacyCode input,PrivacyLock privacy) =>
        {
            privacy.SetCode(input.Code);
            return Results.NoContent();
        }).RequireLocalCliAction("set-code");
        routes.MapGet("/devices", (RemoteDevices devices) => Results.Ok(devices.List())).RequireLoopback();
        routes.MapPost("/devices/key", async (RemoteDevices devices,CancellationToken ct) => Results.Ok(await devices.Issue(ct))).RequireFullControlPage();
        routes.MapPost("/devices/cli-key", async (RemoteDevices devices,CancellationToken ct) => Results.Ok(await devices.Issue(ct))).RequireLocalCliAction("issue-key");
        routes.MapDelete("/devices/{id:guid}", (Guid id,bool? revoke,RemoteDevices devices) =>
        {
            devices.Disconnect(id,revoke==true);
            return Results.NoContent();
        }).RequireFullControlPage();
    }

    internal static bool AllowedWhileLocked(PathString path) =>
        path == "/api/page" || path == "/api/events" || path == "/api/events/wake" ||
        path == "/api/access/privacy" || path == "/api/access/privacy/unlock" || path == "/api/access/privacy/cli-unlock" ||
        path.StartsWithSegments("/api/agent");
}
