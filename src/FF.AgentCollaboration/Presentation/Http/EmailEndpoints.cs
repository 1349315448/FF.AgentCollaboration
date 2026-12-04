using FF.AgentCollaboration.Application;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace FF.AgentCollaboration.Presentation.Http;

internal static class EmailEndpoints
{
    internal static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/email");
        group.MapGet("", (SmtpEmailChannel email)=>email.Settings()).RequireLoopback();
        group.MapPut("", (SmtpEmailChannel email,EmailConfiguration input)=>email.Save(input)).RequireFullControlPage();
        group.MapPost("/test", (SmtpEmailChannel email,CancellationToken ct)=>email.Test(ct)).RequireFullControlPage();
    }
}
