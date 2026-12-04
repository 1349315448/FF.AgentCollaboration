using FF.AgentCollaboration.Application;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace FF.AgentCollaboration.Presentation.Http;

internal static class EmailEndpoints
{
    internal static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/email");
        group.AddEndpointFilter((context,next) => (HttpMethods.IsGet(context.HttpContext.Request.Method)
            ? WorkbenchHost.IsLoopback(context.HttpContext) : WorkbenchHost.IsFullControlPage(context.HttpContext))
            ? next(context) : ValueTask.FromResult<object?>(Results.StatusCode(403)));
        group.MapGet("", (EmailNotifications email) => email.Settings());
        group.MapPut("", (EmailNotifications email, EmailConfiguration input) => email.Save(input));
        group.MapPost("/test", (EmailNotifications email,CancellationToken ct) => email.Test(ct));
    }
}
