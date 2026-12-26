using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Shared;

namespace FF.AgentCollaboration.Application;

internal sealed partial class PluginToolGateway
{
    private async Task<UserConfirmationResult> ApproveAction(UserConfirmation card,bool remember)
    {
        Ticket plan;
        lock(vault.LaunchGate)
        {
            if(!awaitingActions.Remove(card.Id,out var saved) || saved.Window!=card.Requester ||
                saved.Topic!=card.Topic || remember&&!card.Request.CanRemember) throw Changed();
            plan=saved;
        }
        return await RunFlow(new(card.Id,plan,null),remember,CancellationToken.None);
    }

    private void CheckAction(Ticket plan)
    {
        lock(vault.LaunchGate)
        {
            using var db=new WorkbenchStore(startup.Root);
            Recheck(db,plan);
        }
    }

    private void RememberAction(Ticket plan)
    {
        lock(vault.LaunchGate)
        {
            using var db=new WorkbenchStore(startup.Root);
            db.ChangePlugin(()=>{
                Recheck(db,plan);
                foreach(var s in plan.Steps.Where(s=>s.Right==null))
                {
                    if(!s.Enabled)throw Changed();
                    db.SaveTarget(plan.Project,plan.Window,s.Call.Plugin,s.Profile,s.Call.Server,s.Call.Tool,
                        TargetKey(s),"流程限定 · "+s.Target,s.Revision);
                }
            });
        }
    }

    private async Task<JsonObject> RunStep(Flow flow,Ticket plan,ActionStep step,CancellationToken ct)
    {
        var call=step.Call;
        ct.ThrowIfCancellationRequested();
        Pending expected;
        lock(vault.LaunchGate)
        {
            using var db=new WorkbenchStore(startup.Root);
            Recheck(db,plan);
            if(call.Plugin==Platform)
            {
                flow.Dispatch();
                var result=AgentOperations.Call(startup.Root,plan.Grant,call.Tool,call.Arguments,null);
                return new(){["result"]=JsonNode.Parse(result.Body)};
            }
            var ctx=Resolve(db,plan.Grant,call.Plugin);
            var server=Server(db,ctx,call.Server,call);
            expected=new(plan.Grant,plan.Window,plan.Topic,call,Revision(ctx,server),
                PluginToolPolicy.TargetDigest(ctx.Plugin,ctx.Window,call.Tool,call.Arguments),plan.Until);
        }
        return await Invoke(plan.Grant,call.Plugin,call.Server,call,expected,ct,beforeCall:catalog=>{
            if(Declaration(catalog,call)!=step.Schema)throw Changed();
            CheckAction(plan);
            flow.Dispatch();
        });
    }

    private static bool NeedsAttention(JsonObject reply)
    {
        if(reply["isError"]?.ToJsonString()=="true" || reply["rpcError"]!=null)return true;
        static bool Blocked(JsonNode? value)=>value is JsonObject obj &&
            (obj["status"]?.ToString()?.ToLowerInvariant() is "awaiting_user" or "pending" or "rejected" or "failed" or "error"
                or "cancelled" or "canceled" or "denied" or "running" or "requires_approval" or "awaiting_approval" ||
             obj["requiresApproval"]?.ToJsonString()=="true" || obj["healthy"]?.ToJsonString()=="false" ||
             obj["confirmationId"]!=null && obj["status"]==null ||
             obj["ok"]?.ToJsonString()=="false" || obj["success"]?.ToJsonString()=="false");
        if(Blocked(reply["structuredContent"]))return true;
        foreach(var item in reply["content"]?.AsArray()??[])
        {
            var text=item?["text"]?.ToString();
            if(text?.TrimStart().StartsWith('{')!=true)continue;
            try { if(Blocked(JsonNode.Parse(text)))return true; }
            catch(JsonException) { /* Plain MCP text can begin with a brace. */ }
        }
        return false;
    }

    private async Task RunActions(Flow flow,Ticket plan,CancellationToken ct)
    {
        foreach(var step in plan.Steps)
        {
            BeginStep(flow);
            var result=await RunStep(flow,plan,step,ct);
            flow.AddResult(result);
            if(NeedsAttention(result))throw new WorkbenchError("工具报错或仍需外部确认，未继续后续步骤");
            flow.Complete();
        }
    }
}
