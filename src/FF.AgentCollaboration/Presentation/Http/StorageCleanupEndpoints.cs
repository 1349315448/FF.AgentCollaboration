using FF.AgentCollaboration.Application;
using FF.AgentCollaboration.Infrastructure.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace FF.AgentCollaboration.Presentation.Http;

internal static class StorageCleanupEndpoints
{
    private sealed record LogCleanupRequest(int? Days);

    internal static void Map(WebApplication app, WorkbenchStartup startup)
    {
        var logs = app.MapGroup("/api/settings/logs");
        logs.MapGet("", () =>
        {
            using var store = new WorkbenchStore(startup.Root);
            return new { total = store.LogCount() };
        });
        logs.MapPost("/cleanup", (LogCleanupRequest input, WorkbenchEvents events) =>
        {
            using var store = new WorkbenchStore(startup.Root);
            var result = store.CleanLogs(input.Days);
            events.Changed();
            return result;
        });

        var cache = app.MapGroup("/api/settings/cache").RequireFullControlPage("请从当前工作台页面管理缓存");
        cache.MapGet("", (HttpContext http, WorkbenchEvents events) =>
        {
            if (!Guid.TryParse(http.Request.Headers["X-FF-View"], out var page) ||
                events.PageClosed(page, WorkbenchAccess.DeviceScope(http)).IsCancellationRequested)
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            using var store = new WorkbenchStore(startup.Root);
            return Results.Ok(store.CacheStats());
        });
        cache.MapPost("/cleanup", () =>
        {
            using var store = new WorkbenchStore(startup.Root);
            return store.CleanCache();
        });
    }
}
