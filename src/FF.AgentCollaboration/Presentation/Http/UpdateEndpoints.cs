using FF.AgentCollaboration.Application;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Updates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace FF.AgentCollaboration.Presentation.Http;

internal static class UpdateEndpoints
{
    internal static void Map(WebApplication app,WorkbenchStartup startup)
    {
        var updates=new ManagedUpdates("workbench",UpdateSupervisor.Version(typeof(Workbench).Assembly),app.Configuration,app.Lifetime);
        var local=app.MapGroup("/api/updates").AddEndpointFilter((context,next)=>
            WorkbenchHost.IsLoopback(context.HttpContext)?next(context):ValueTask.FromResult<object?>(Results.StatusCode(403)));

        List<RestartTask> Tasks()
        {
            if(!startup.Ready.IsCompletedSuccessfully)return [];
            using var db=new WorkbenchStore(startup.Root);
            return db.PendingRestartTasks();
        }

        string Start(UpdateRequest input,Workbench workbench,string? agent=null,UpdateAuthorization? approval=null)
        {
            var selected=(input.Tasks??[]).Select(WorkbenchInput.Id).ToArray();
            return updates.Schedule(input with {Tasks=selected},workbench.IdleForUpdate,(operation,ids)=>
            {
                using var db=new WorkbenchStore(startup.Root);
                if (agent!=null && (!db.Windows().Any(window=>window.Id==agent && (approval!=null || window.AllowPlatformUpdate))
                    || db.DedicatedReader(agent)))
                    throw new UpdateFailure("当前 Agent 的更新权限已撤销");
                try { db.BindRestartTasks(operation,ids); }
                catch(Microsoft.Data.Sqlite.SqliteException) { throw new UpdateFailure("无法保存此次重启的任务，请重试。"); }
            },approval is null?null:(operation,status)=>
            {
                using var db=new WorkbenchStore(startup.Root);
                db.FailUpdateApproval(approval.Id,operation,status);
                app.Services.GetService<WorkbenchEvents>()?.Changed();
            });
        }

        IResult Schedule(UpdateRequest input,Workbench workbench,string? agent=null)
        {
            if(!startup.Ready.IsCompletedSuccessfully)return Results.Conflict(new {error="请先完成工作台初始化"});
            try
            {
                var id=Start(input,workbench,agent);
                return Results.Accepted(value:new {id,status="scheduled"});
            }
            catch(UpdateFailure error){return Results.Conflict(new {error=error.Message});}
        }

        UpdateRequest ForAgent(string id,string action,string? version,string mode) =>
            new(action,version,mode,Tasks().Where(task=>task.Window==id && !task.Assigned).Select(task=>task.Id).ToArray());

        IResult Approve(WorkbenchStore db,UpdateAuthorization approval,Workbench workbench,bool remember)
        {
            if (!db.ClaimUpdateApproval(approval.Id,"scheduling")) return Results.Ok(db.UpdateApproval(approval.Id));
            try
            {
                var window=db.Window(approval.Window);
                if (db.DedicatedReader(window.Id) || db.Topic(window.TopicId).Status!="active")
                    throw new UpdateFailure("Agent 已不可执行此任务");
                string operation=Start(ForAgent(window.Id,approval.Action,approval.Version,approval.Mode),workbench,window.Id,approval);
                db.SettleUpdateApproval(approval,"scheduled",operation,remember);
                return Results.Ok(db.UpdateApproval(approval.Id));
            }
            catch(UpdateFailure error)
            {
                db.SettleUpdateApproval(approval,"pending",null,false);
                return Results.Conflict(new {error=error.Message});
            }
            catch
            {
                db.SettleUpdateApproval(approval,"interrupted",null,false);
                throw;
            }
        }

        local.MapGet("",async (CancellationToken ct)=>new {release=await updates.Check(ct),tasks=Tasks()});
        local.MapGet("/progress",()=>new {release=updates.Status,tasks=Tasks()});
        local.MapPost("",(HttpRequest request,UpdateRequest input,Workbench workbench)=>
            WorkbenchHost.IsFullControlPage(request.HttpContext)
                ? Schedule(input,workbench) : Results.Json(new {error="请从本机工作台安排更新或重启"},statusCode:403));
        local.MapPost("/cancel",(HttpRequest request)=>
            !WorkbenchHost.IsFullControlPage(request.HttpContext)
                ? Results.Json(new {error="请从本机工作台取消安排"},statusCode:403)
                : updates.Cancel()?Results.NoContent():Results.Conflict(new {error="当前更新已经结束或正在重启"}));
        local.MapPost("/authorizations/{id}",(string id,UpdateDecision input,HttpContext context,Workbench workbench)=>
        {
            if (!WorkbenchHost.IsFullControlPage(context)) return Results.StatusCode(403);
            using var db=new WorkbenchStore(startup.Root);
            var approval=db.UpdateApproval(WorkbenchInput.Id(id));
            if (input.Decision=="revoke")
            {
                db.RevokeUpdateScope(approval);
                return Results.NoContent();
            }
            if (input.Decision=="reject")
            {
                db.ClaimUpdateApproval(approval.Id,"rejected");
                return Results.Ok(db.UpdateApproval(approval.Id));
            }
            if (input.Decision is not ("once" or "remember")) return Results.BadRequest(new {error="请选择授权方式"});
            return Approve(db,approval,workbench,input.Decision=="remember");
        });
        local.MapPost("/agent",async (HttpRequest request,AgentUpdate input,Workbench workbench,CancellationToken ct)=>
        {
            if(!startup.Ready.IsCompletedSuccessfully || request.Headers.Authorization.ToString() is not {Length:71} bearer ||
                !bearer.StartsWith("Bearer ",StringComparison.Ordinal) || !FederationPolicy.IsSecret(bearer[7..]))
                return Results.StatusCode(403);
            using var db=new WorkbenchStore(startup.Root);
            var caller=db.Caller(bearer[7..]);
            if(db.DedicatedReader(caller.Id))return Results.StatusCode(403);
            if(input.Action=="check")return Results.Ok(await updates.Check(ct));
            string mode=input.Mode??"idle";
            if (input.Action is not ("restart" or "apply") || mode is not ("idle" or "now") ||
                (input.Action=="apply" && !Version.TryParse(input.Version,out _)))
                return Results.BadRequest(new {error="请选择更新操作、目标版本和执行时机"});
            string version=input.Action=="restart"?"":input.Version!;
            if (input.MessageId is not {Length:>0} original)
                return caller.AllowPlatformUpdate ? Schedule(ForAgent(caller.Id,input.Action,version,mode),workbench,caller.Id) :
                    Results.Json(new {error="请提供原群任务的 MSG_ID，在任务下发起授权"},statusCode:403);
            var approval=db.RequestUpdateApproval(caller,original,input.Action,version,mode);
            if (approval.Status=="pending" && (caller.AllowPlatformUpdate || db.CanUpdate(approval)))
                return Approve(db,approval,workbench,false);
            return Results.Ok(new {id=approval.Id,status=approval.Status=="pending"?"awaiting_user":approval.Status,approval.Operation});
        });
    }

    private sealed record AgentUpdate(string Action,string? Version,string? Mode,string? MessageId);
    private sealed record UpdateDecision(string Decision);
}
