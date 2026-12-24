using FF.AgentCollaboration.Application;
using FF.AgentCollaboration.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace FF.AgentCollaboration.Presentation.Http;

internal static class VoiceEndpoints
{
    internal static VoiceScope Page(HttpContext http) =>
        SecretEndpoints.Page(http) is { } page && !http.Request.Headers.ContainsKey("X-FF-Access")
        ? new(page.Id,page.Device) : throw new WorkbenchError("请使用已解锁的全控页面",WorkbenchFailure.Forbidden);

    internal static void Map(WebApplication app)
    {
        // Browser sockets carry the live page in the query, like TerminalSocket.
        app.MapGet("/api/voice/session",async (HttpContext http,VoiceSessionService sessions)=>{
            if(!http.WebSockets.IsWebSocketRequest || http.Request.Headers.ContainsKey("X-FF-Access") ||
                !Guid.TryParse(http.Request.Query["page"],out var id))
            { http.Response.StatusCode=403;return; }
            var owner=new VoiceScope(id,WorkbenchAccess.DeviceScope(http));
            using var socket=await http.WebSockets.AcceptWebSocketAsync();
            await sessions.Run(owner,http.Request.Query["mode"].ToString(),socket,http.RequestAborted,
                http.Request.Query["topic"],http.Request.Query["view"].ToString() switch {
                    "terminal"=>"terminal","chat"=>"chat","workstation"=>"workstation",_=>"unknown"});
        }).RequireLoopback();
        var group=app.MapGroup("/api/voice").RequireFullControlPage();
        group.MapGet("/settings",(VoiceGateway gateway,HttpContext http)=>gateway.Configuration(Page(http)));
        group.MapPut("/settings",(VoiceGateway gateway,HttpContext http,VoiceOptions input)=>
            gateway.Configuration(Page(http),input)).RequirePhysicalLocalPage();
        group.MapDelete("/settings/profiles/{id}",(VoiceGateway gateway,HttpContext http,string id,string version)=>
            gateway.RemoveProfile(Page(http),id,version)).RequirePhysicalLocalPage();
        group.MapGet("/availability",(VoiceGateway gateway,HttpContext http)=>gateway.Availability(Page(http)));
        group.MapDelete("/audit",(VoiceGateway gateway,HttpContext http)=>{
            gateway.ClearHistory(Page(http));return Results.NoContent();
        }).RequirePhysicalLocalPage();
        group.MapGet("/audit",(VoiceGateway gateway,HttpContext http,int? limit)=>gateway.History(Page(http),limit??100));
        group.MapGet("/tools",(VoiceGateway gateway,HttpContext http)=>gateway.Discover(Page(http)));
        group.MapPost("/tools/{tool}",(VoiceGateway gateway,HttpContext http,string tool,VoiceRequest input)=>
            gateway.Call(Page(http),tool,input));
        group.MapPost("/target",(VoiceGateway gateway,HttpContext http,VoiceRecipient target)=>gateway.CheckRecipient(Page(http),target));
        group.MapPost("/eligible",(VoiceGateway gateway,HttpContext http,VoiceCard card)=>gateway.Eligible(Page(http),card));
        group.MapPost("/confirm",(VoiceGateway gateway,HttpContext http,VoiceCard card)=>gateway.Decide(Page(http),card,true));
        group.MapPost("/cancel",(VoiceGateway gateway,HttpContext http,VoiceCard card)=>gateway.Decide(Page(http),card,false));
    }
}
