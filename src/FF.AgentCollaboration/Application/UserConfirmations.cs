using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace FF.AgentCollaboration.Application;

internal sealed class UserConfirmations(WorkbenchStartup startup, WorkbenchEvents events, PluginService plugins,
    PluginToolGateway pluginTools, ILogger<UserConfirmations> logger)
{
    internal static void RequireActivePage(WorkbenchEvents events,SecretPage? page)
    {
        if(page is not { } view || !events.ActivePage(view.Id,view.Device))
            throw new WorkbenchError("请在当前已连接的工作台页面处理确认卡片",WorkbenchFailure.Forbidden);
    }

    internal async Task<UserConfirmation> Decide(string topic,string id,UserConfirmationDecision decision,SecretPage? page)
    {
        if (decision.Decision=="close")
        {
            RequireActivePage(events,page);
            if (decision.ChoiceId!=null || decision.Remember) throw new WorkbenchError("关闭问题不能同时选择或授权");
            using var store=new WorkbenchStore(startup.Root);
            var closed=store.CloseQuestion(WorkbenchInput.Id(topic),WorkbenchInput.Id(id));
            events.Wake();
            return closed;
        }
        if (decision.ChoiceId==null && decision.Decision is not ("confirm" or "reject"))
            throw new WorkbenchError("请选择确认或拒绝");
        using var db=new WorkbenchStore(startup.Root);
        topic=WorkbenchInput.Id(topic);
        id=WorkbenchInput.Id(id);
        var kind=db.ConfirmationKind(topic,id);
        if (PluginConfirmation.Handles(kind)) return plugins.DecideCard(db,page,topic,id,decision);
        if (kind==PluginToolGateway.ConfirmationKind) RequireActivePage(events,page);
        if (kind=="schedule_create")
        {
            var scheduled=db.CompleteScheduleCard(topic,id,decision,card=>TaskSchedulerService.Create(db,card),
                ()=>RequireActivePage(events,page));
            events.Wake();
            return scheduled;
        }
        var card=db.ClaimConfirmation(topic,id,decision);
        // The data_version reader owns publication. Wake it for each committed transition.
        events.Wake();
        if (card.Status!="running") return card;

        UserConfirmation Finish(string status,UserConfirmationResult result)
        {
            var finished=db.FinishConfirmation(card,status,result);
            events.Wake();
            return finished;
        }

        if (decision.Decision=="reject")
        {
            if (kind==PluginToolGateway.ConfirmationKind) pluginTools.Reject(id);
            return Finish("rejected",new("用户已拒绝"));
        }

        UserConfirmationResult result;
        try { result=kind==PluginToolGateway.ConfirmationKind
            ? await pluginTools.ExecuteApproved(card,decision.Remember) : await ConfirmationExecution.Execute(card); }
        catch (WorkbenchError error) { return Finish("failed",new(error.Message)); }
        catch (Exception error)
        {
            logger.LogWarning("Confirmation {ConfirmationId} failed: {ErrorType}",card.Id,error.GetType().Name);
            return Finish("failed",new(card.Request.Kind=="release_sign"
                ? "签名失败，请检查密钥、文件和权限" : "本机执行失败，请检查命令和工作目录"));
        }
        return Finish(result.ExitCode is null or 0 ? "completed" : "failed",result);
    }
}
