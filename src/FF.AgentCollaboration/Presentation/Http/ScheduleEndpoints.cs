using FF.AgentCollaboration.Application;
using FF.AgentCollaboration.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace FF.AgentCollaboration.Presentation.Http;

internal static class ScheduleEndpoints
{
    private sealed record EnableInput(bool Enabled);

    internal static void Map(WebApplication app)
    {
        var routes=app.MapGroup("/api/topics/{topic}/schedules").RequireFullControlPage();
        routes.MapGet("",(string topic,HttpContext http,WorkbenchEvents events,TaskSchedulerService scheduler)=>{
            RequireActive(http,events);
            return Results.Ok(scheduler.Catalog(WorkbenchInput.Id(topic)));
        });
        routes.MapPut("/{id}",(string topic,string id,EnableInput input,HttpContext http,WorkbenchEvents events,TaskSchedulerService scheduler)=>{
            RequireActive(http,events);
            scheduler.Enable(WorkbenchInput.Id(topic),WorkbenchInput.Id(id),input.Enabled);
            return Results.NoContent();
        });
        routes.MapPost("/{id}/trigger",(string topic,string id,HttpContext http,WorkbenchEvents events,TaskSchedulerService scheduler)=>{
            RequireActive(http,events);
            return Results.Ok(new { outcome=scheduler.Trigger(WorkbenchInput.Id(topic),WorkbenchInput.Id(id)) });
        });
        routes.MapDelete("/{id}",(string topic,string id,HttpContext http,WorkbenchEvents events,TaskSchedulerService scheduler)=>{
            RequireActive(http,events);
            scheduler.Delete(WorkbenchInput.Id(topic),WorkbenchInput.Id(id));
            return Results.NoContent();
        });
    }

    private static void RequireActive(HttpContext http,WorkbenchEvents events)
    {
        if (!Guid.TryParse(http.Request.Headers["X-FF-View"],out var page) ||
            !events.ActivePage(page,WorkbenchAccess.DeviceScope(http)))
            throw new WorkbenchError("请从当前工作台页面管理定时任务",WorkbenchFailure.Forbidden);
    }
}
