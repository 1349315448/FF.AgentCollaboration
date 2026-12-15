using System.Security.Cryptography;
using System.Text.Json;
using FF.AgentCollaboration.Application;
using FF.AgentCollaboration.Updates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;

namespace FF.AgentCollaboration.Presentation.Http;

internal static class LocalUpdateEndpoints
{
    internal sealed record Decision(string Ticket);
    private sealed record Preview(Guid Page,string Ticket,LocalUpdate Package,string[] Tasks);

    internal static void Map(RouteGroupBuilder routes,ManagedUpdates updates,Func<string[]> tasks,
        Func<Workbench,LocalUpdate,string[],string> install)
    {
        var local=routes.MapGroup("/local").RequirePhysicalLocalPage();
        var gate=new Lock();
        Preview? pending=null;
        bool reading=false;
        void Discard(Preview? entry)
        {
            lock(gate)
            {
                if(entry==null || entry!=pending)return;
                pending=null;
                entry.Package.Dispose();
            }
        }

        local.MapPost("/preview",async (HttpContext http,WorkbenchEvents events,IHostApplicationLifetime lifetime,CancellationToken ct)=>
        {
            if(SecretEndpoints.Page(http) is not { } page || !events.ActivePage(page.Id,page.Device))return Results.StatusCode(403);
            if(http.Request.ContentType!="application/octet-stream")return Results.BadRequest(new {error="请选择工作台安装包"});
            if(http.Request.ContentLength>ManagedUpdates.ArchiveLimit)return Results.StatusCode(413);
            var size=http.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if(size is {IsReadOnly:false})size.MaxRequestBodySize=ManagedUpdates.ArchiveLimit;
            lock(gate)
            {
                if(reading)return Results.Conflict(new {error="正在校验另一个更新包"});
                reading=true;
            }
            LocalUpdate? package=null;
            try
            {
                package=await OfflineArchive.Read(updates,http.Request.Body,ct);
                if(!events.ActivePage(page.Id,page.Device))return Results.StatusCode(403);
                var entry=new Preview(page.Id,Guid.NewGuid().ToString("N"),package,tasks());
                lock(gate)
                {
                    Discard(pending);
                    pending=entry;
                    package=null;
                }
                _=Expire(entry,events.PageClosed(page.Id,page.Device),lifetime.ApplicationStopping);
                return Results.Ok(new {entry.Ticket,entry.Package.Version,entry.Package.Asset.Rid,taskCount=entry.Tasks.Length});
            }
            catch(Microsoft.AspNetCore.Http.BadHttpRequestException){throw;}
            catch(UpdateFailure ex){return Results.Conflict(new {error=ex.Message});}
            catch(Exception ex) when(ex is IOException or JsonException or ArgumentException or FormatException or CryptographicException or UnauthorizedAccessException)
            { return Results.BadRequest(new {error="无法读取安装包或签名，请使用完整的官方压缩包。"}); }
            finally { package?.Dispose();lock(gate)reading=false; }
        });
        async Task Expire(Preview entry,CancellationToken page,CancellationToken shutdown)
        {
            using var timer=CancellationTokenSource.CreateLinkedTokenSource(page,shutdown);
            try { await Task.Delay(TimeSpan.FromMinutes(5),timer.Token); }
            catch(OperationCanceledException) when(timer.IsCancellationRequested) { }
            finally { Discard(entry); }
        }

        local.MapPost("/{action}",(string action,Decision input,HttpContext http,Workbench workbench,WorkbenchEvents events)=>
        {
            if(SecretEndpoints.Page(http) is not { } page || !events.ActivePage(page.Id,page.Device))return Results.StatusCode(403);
            lock(gate)
            {
                if(pending is not { } entry || entry.Page!=page.Id || entry.Ticket!=input.Ticket)
                    return Results.Conflict(new {error="更新预览已失效，请重新选择安装包"});
                if(action=="discard"){Discard(entry);return Results.NoContent();}
                if(action!="apply")return Results.NotFound();
                try
                {
                    var id=install(workbench,entry.Package,entry.Tasks);
                    pending=null;
                    return Results.Accepted(value:new {id,status="scheduled"});
                }
                catch(UpdateFailure ex){Discard(entry);return Results.Conflict(new {error=ex.Message});}
            }
        });
    }
}
