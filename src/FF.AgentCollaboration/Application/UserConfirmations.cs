using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace FF.AgentCollaboration.Application;

internal sealed class UserConfirmations(WorkbenchStartup startup, WorkbenchEvents events, ILogger<UserConfirmations> logger)
{
    internal async Task<UserConfirmation> Decide(string topic,string id,UserConfirmationDecision decision)
    {
        if (decision.ChoiceId==null && decision.Decision is not ("confirm" or "reject"))
            throw new WorkbenchError("请选择确认或拒绝");
        using var db=new WorkbenchStore(startup.Root);
        var (card,choice)=db.ClaimConfirmation(WorkbenchInput.Id(topic),WorkbenchInput.Id(id),decision);
        events.Changed();

        UserConfirmation Finish(string status,UserConfirmationResult result)
        {
            var finished=db.FinishConfirmation(card,status,result);
            events.Changed();
            return finished;
        }

        if (choice!=null) return Finish("completed",new("用户已选择："+choice.Label,ChoiceId:choice.Id));
        if (decision.Decision=="reject") return Finish("rejected",new("用户已拒绝"));

        UserConfirmationResult result;
        try { result=await ConfirmationExecution.Execute(card); }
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
