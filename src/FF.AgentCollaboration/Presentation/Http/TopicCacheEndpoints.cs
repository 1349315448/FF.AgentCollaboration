using System.Text.Json;
using FF.AgentCollaboration.Application;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace FF.AgentCollaboration.Presentation.Http;

internal static class TopicCacheEndpoints
{
    internal static void Map(WebApplication app,WorkbenchStartup startup)
    {
        var cache=new TopicCache();
        var routes=app.MapGroup("/api/topics/{topic}/output-cache").RequireFullControlPage("请从当前全控页面管理小组缓存");
        routes.MapPost("/preview",(string topic,JsonElement body,HttpContext http,WorkbenchEvents events)=>
            Run(topic,body,http,events,false));
        routes.MapPost("/clean",(string topic,JsonElement body,HttpContext http,WorkbenchEvents events)=>
            Run(topic,body,http,events,true));

        object Run(string topic,JsonElement body,HttpContext http,WorkbenchEvents events,bool clean)
        {
            if (SecretEndpoints.Page(http) is not { } page || !events.ActivePage(page.Id,page.Device))
                throw new WorkbenchError("请在活动工作台页面操作",WorkbenchFailure.Forbidden);
            if (http.Request.QueryString.HasValue || body.ValueKind!=JsonValueKind.Object ||
                body.EnumerateObject().Count()!=(clean?2:1) ||
                !body.TryGetProperty("days",out var n) || n.ValueKind!=JsonValueKind.Number || !n.TryGetInt32(out var days))
                throw new WorkbenchError("仅接受预设的清理范围");
            using var db=new WorkbenchStore(startup.Root);
            if (!clean) return cache.Preview(db,page,topic,days);
            if (!body.TryGetProperty("token",out var token) || token.ValueKind!=JsonValueKind.String)
                throw new WorkbenchError("请先预览并确认");
            return cache.Clean(db,page,topic,days,WorkbenchInput.Id(token.GetString()),
                ()=>!http.RequestAborted.IsCancellationRequested && events.ActivePage(page.Id,page.Device));
        }
    }
}
