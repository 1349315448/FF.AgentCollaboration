using System.Text.Json.Nodes;
using System.Runtime.CompilerServices;
using FF.AgentCollaboration.Application;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace FF.AgentCollaboration.Presentation.Http;

internal static class AgentCommandEndpoints
{
    internal static void Map(WebApplication app, WorkbenchStartup startup)
    {
        var group=app.MapGroup("/api/agent");
        group.RequireLoopback();
        group.MapPost("/commands/{name}",async (string name, JsonObject input,HttpContext context, Workbench workbench,
            NotificationService notifications,PluginToolGateway pluginTools) =>
        {
            string grant=context.Request.Headers["X-FF-Window-Grant"].ToString();
            using var state=new WorkbenchStore(startup.Root);
            var caller=AgentOperations.Caller(state,grant);
            if (!AgentCommands.All.TryGetValue(name,out var definition)) throw new WorkbenchError("未知命令", WorkbenchFailure.NotFound);
            AgentCommandInput.Validate(definition["inputSchema"]!,input);
            IResult Respond(AgentReply reply,bool text=false)
            {
                if (reply.Hint is { } hint) context.Response.Headers[DeliveryInbox.HintHeader]=DeliveryInbox.EncodeHint(hint);
                return text ? Results.Json(new {text=reply.Body}) : Results.Text(reply.Body,"application/json");
            }
            if (name is CollaborationTools.ActionPlan or CollaborationTools.ListPluginTools or CollaborationTools.CallPluginTool)
            {
                var result=await pluginTools.Run(grant,name,input,context.RequestAborted);
                if (result["status"]?.ToString()=="awaiting_user" && result["confirmationId"]?.GetValue<string>() is { } pending)
                    notifications.QueueConfirmation(caller.TopicId,pending,"确认插件操作");
                return Respond(DeliveryInbox.Describe(state,caller.Id,result.ToJsonString()));
            }
            if (name == CollaborationTools.NotifyUserEmail)
            {
                if (state.DedicatedReader(caller.Id))
                    throw new WorkbenchError("专用审阅终端不能发送用户邮件",WorkbenchFailure.Forbidden);
                var result=await notifications.Notify(caller.TopicId,new((string?)input["kind"],(string?)input["title"],
                    (string?)input["summary"],(string?)input["dedupeKey"],(string?)input["taskId"]),context.RequestAborted);
                return Respond(DeliveryInbox.Describe(state,caller.Id,System.Text.Json.JsonSerializer.Serialize(result,
                    System.Text.Json.JsonSerializerOptions.Web)));
            }
            if (name==CollaborationTools.FinishTopic)
            {
                var topic=await workbench.ArchiveTopic(caller.TopicId,grant,WorkbenchInput.Text((string?)input["summary"],"完成摘要",2000),context.RequestAborted);
                return Respond(DeliveryInbox.Describe(state,caller.Id,System.Text.Json.JsonSerializer.Serialize(
                    new {id=topic.Id,status=topic.Status,summary=topic.FinishSummary,released=true})));
            }
            if (name==CollaborationTools.Receive)
            {
                bool activePull=!context.Request.Headers.ContainsKey("X-FF-Platform-Terminal");
                var (_,body)=DeliveryInbox.Receive(state,grant,caller,input,activePull);
                return Respond(activePull ? DeliveryInbox.Describe(state,caller.Id,body) : new(body));
            }
            var reply=AgentOperations.Call(startup.Root,grant,name,input,context.Connection.LocalPort);
            if (name == CollaborationTools.RequestUserConfirmation && JsonNode.Parse(reply.Body) is JsonObject createdCard &&
                (bool?)createdCard["reused"] != true && (string?)createdCard["id"] is string card)
                notifications.QueueConfirmation(caller.TopicId,card,(string)input["title"]!);
            return Respond(reply,DeliveryInbox.IsTextCommand(name));
        });
        group.MapPost("/platform-terminal/activity",(string value,HttpContext context,Workbench host)=>{
            using var state=new WorkbenchStore(startup.Root);
            var caller=AgentOperations.Caller(state,context.Request.Headers["X-FF-Window-Grant"].ToString());
            host.PlatformTerminals.PlatformActivity(caller.Id,context.Request.Headers["X-FF-Platform-Terminal"].ToString(),value);
            return Results.NoContent();
        });
        group.MapPost("/platform-terminal/status",(PlatformTerminalStatus status,HttpContext context,Workbench host)=>{
            using var state=new WorkbenchStore(startup.Root);
            var caller=AgentOperations.Caller(state,context.Request.Headers["X-FF-Window-Grant"].ToString());
            host.PlatformTerminals.UpdatePlatformStatus(caller.Id,context.Request.Headers["X-FF-Platform-Terminal"].ToString(),status);
            return Results.NoContent();
        });
        group.MapPost("/platform-terminal/options",(PlatformTerminalOptions options,HttpContext context,Workbench host)=>{
            using var state=new WorkbenchStore(startup.Root);
            var caller=AgentOperations.Caller(state,context.Request.Headers["X-FF-Window-Grant"].ToString());
            host.PlatformTerminals.UpdatePlatformOptions(caller.Id,context.Request.Headers["X-FF-Platform-Terminal"].ToString(),options);
            return Results.NoContent();
        });
        group.MapPost("/platform-terminal/transcript",(PlatformTranscriptBatch batch,HttpContext context,Workbench host)=>{
            using var state=new WorkbenchStore(startup.Root);
            var caller=AgentOperations.Caller(state,context.Request.Headers["X-FF-Window-Grant"].ToString());
            host.PlatformTerminals.UpdateTranscript(caller.Id,context.Request.Headers["X-FF-Platform-Terminal"].ToString(),batch);
            return Results.NoContent();
        });
        group.MapPost("/receipts/{id}",(string id,HttpContext context,WorkbenchEvents events)=>
        {
            using var state=new WorkbenchStore(startup.Root);
            state.ConfirmNativeRead(context.Request.Headers["X-FF-Window-Grant"].ToString(),WorkbenchInput.Id(id));
            events.StateChanged();
            return Results.NoContent();
        });
        group.MapPost("/native-inbox/{id}/processing",(string id,bool? failed,HttpContext context,WorkbenchEvents events)=>
        {
            using var state=new WorkbenchStore(startup.Root);
            state.UpdateDshClaim(context.Request.Headers["X-FF-Window-Grant"].ToString(),WorkbenchInput.Id(id),failed==true);
            if (failed==true) events.StateChanged();
            return Results.NoContent();
        });
        group.MapGet("/native-inbox",(HttpContext context,WorkbenchEvents events)=>
        {
            string grant=context.Request.Headers["X-FF-Window-Grant"].ToString();
            using var db=new WorkbenchStore(startup.Root);
            if (!AgentOperations.Caller(db,grant).PlatformInbox) return Results.StatusCode(403);
            return TypedResults.ServerSentEvents(Offers(grant,events,context.RequestAborted));
        });
        async IAsyncEnumerable<string> Offers(string grant,WorkbenchEvents events,[EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var _ in events.Subscribe(ct))
            {
                using var db=new WorkbenchStore(startup.Root);
                string? offer;
                try { offer=db.NextNativeOffer(grant); }
                catch (WorkbenchError) { yield break; }
                yield return offer ?? "-";
            }
        }
    }
}
