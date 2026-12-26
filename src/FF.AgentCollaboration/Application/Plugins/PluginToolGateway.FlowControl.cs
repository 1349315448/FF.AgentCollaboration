using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Application;

internal sealed partial class PluginToolGateway
{
    internal sealed record FlowDecision(string Action);

    internal JsonObject ControlFlow(string topic,string id,FlowDecision input,SecretPage? page)
    {
        vault.RequirePage(page);
        if(input.Action!="terminate")throw new WorkbenchError("此入口仅允许终止运行中的流程");
        lock(vault.LaunchGate)
        {
            using var db=new WorkbenchStore(startup.Root);
            var card=db.FlowCard(topic,id);
            if(card.Status!="running" || !flows.TryGetValue(id,out var flow) || flow.Topic!=topic)throw Changed();
            lock(flow)
            {
                if(flow.Finished || flow.Done==flow.Tools.Length)throw Changed();
                flow.Stopping=true;
                db.ActionProgress(id,flow.Display("终止中，等待当前操作安全结束。已生效的操作不会回滚。","terminating"));
                events.Wake();
                return new(){["status"]="terminating"};
            }
        }
    }

    // Must hold LaunchGate. An agent cannot assert a missing receipt, change targets or pick a starting index.
    private Flow Remaining(WorkbenchStore db,string grant,string id)
    {
        var caller=db.Caller(grant);
        if(!flows.TryGetValue(id,out var flow) || flow.Grant!=grant || flow.Topic!=caller.TopicId ||
            db.FlowCard(caller.TopicId,id).Status!="failed")throw Changed();
        lock(flow)
        {
            if(!flow.Finished || flow.Retried || flow.Until<=DateTimeOffset.UtcNow || flow.Done>=flow.Tools.Length)
                throw Changed();
            if(flow.Dispatched)throw new WorkbenchError("当前步结果未明，须在原系统核实，禁止跳过或重放",WorkbenchFailure.Conflict);
            return flow;
        }
    }

    private static UserConfirmationRequest Continuation(UserConfirmationRequest request,Flow prior) =>
        request with {Fields=[new("原卡",$"{prior.Id} · 前 {prior.Done} 步已完成，本次仅执行剩余步骤"),..request.Fields!]};

    // Keep the release plugin contract untouched. Rebuild its inputs locally and require a new review.
    private JsonObject ResumeRelease(WorkbenchStore db,Flow flow,string request,Ticket? preview=null)
    {
        var prior=flow.Release!;
        var args=prior.Call.Arguments.DeepClone().AsObject();
        args.Remove("planId");
        args["steps"]=string.Join(",",flow.Tools.Skip(flow.Done));
        var call=prior.Call with {Arguments=args};
        var context=Resolve(db,flow.Grant,call.Plugin);
        var server=Server(db,context,call.Server,call);
        if(Revision(context,server)!=prior.Revision)throw Changed();
        var files=new ReleaseInputs(context.Window.Project,server,args);
        var plan=Inspect(db,context,server,flow.Grant,files);
        var next=prior with {Call=call,TargetDigest=plan.Digest};
        var card=Continuation(ReleaseCard(next,context,server,files,plan),flow);
        if(preview==null)
        {
            var ticket=new Ticket(flow.Grant,prior.Window,prior.Topic,context.Project,request,plan.Digest,[],prior.Expiry,flow.Id);
            return ActionPreview(ticket,card,plan.Ask);
        }
        if(preview.Digest!=plan.Digest || preview.Until<=DateTimeOffset.UtcNow ||
            pending.Concat(executing).Any(p=>p.Value.TargetDigest==plan.Digest) ||
            flows.Values.Any(f=>!f.Finished && f.Release?.TargetDigest==plan.Digest))throw Changed();
        CheckQueue(prior.Window);
        string id=db.StartAction(flow.Grant,request,plan.Digest,card,false)!;
        pending.Add(id,next);
        flow.Retried=true;
        events.Changed();
        return new(){["status"]="awaiting_user",["confirmationId"]=id,["sha256"]=plan.Digest};
    }
}
