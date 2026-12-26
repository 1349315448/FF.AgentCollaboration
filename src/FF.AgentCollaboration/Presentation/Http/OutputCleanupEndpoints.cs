using FF.AgentCollaboration.Application;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace FF.AgentCollaboration.Presentation.Http;

internal static class OutputCleanupEndpoints
{
    private sealed record PreviewRequest(string? Project, int Days);
    private sealed record CleanRequest(string? Project, int Days, string? Token, string[]? Paths, bool ConfirmAttachments = false);

    internal static void Map(WebApplication app, WorkbenchStartup startup)
    {
        var service = new OutputCleanupService();
        var routes = app.MapGroup("/api/projects/output-cleanup")
            .RequireFullControlPage("请从当前全控页面清理项目输出");

        routes.MapPost("/preview", (PreviewRequest body, HttpContext http, WorkbenchEvents events) =>
        {
            if (SecretEndpoints.Page(http) is not { } page || !events.ActivePage(page.Id, page.Device))
                throw new WorkbenchError("请在活动工作台页面操作", WorkbenchFailure.Forbidden);
            if (string.IsNullOrWhiteSpace(body.Project))
                throw new WorkbenchError("请先选择项目");
            using var db = new WorkbenchStore(startup.Root);
            return service.Preview(db, page, body.Project, body.Days);
        });

        routes.MapPost("/clean", (CleanRequest body, HttpContext http, WorkbenchEvents events) =>
        {
            if (SecretEndpoints.Page(http) is not { } page || !events.ActivePage(page.Id, page.Device))
                throw new WorkbenchError("请在活动工作台页面操作", WorkbenchFailure.Forbidden);
            if (string.IsNullOrWhiteSpace(body.Project) || body.Paths == null)
                throw new WorkbenchError("参数不完整");
            using var db = new WorkbenchStore(startup.Root);
            return service.Clean(
                db, page, body.Project, body.Days,
                WorkbenchInput.Id(body.Token), body.Paths, body.ConfirmAttachments,
                () => !http.RequestAborted.IsCancellationRequested && events.ActivePage(page.Id, page.Device));
        });
    }
}
