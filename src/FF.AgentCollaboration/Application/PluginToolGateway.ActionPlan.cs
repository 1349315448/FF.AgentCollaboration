using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Shared;

namespace FF.AgentCollaboration.Application;

internal sealed partial class PluginToolGateway
{
    private sealed record Ticket(string Grant,string Window,string Topic,string Project,string Request,string Digest,
        ActionStep[] Steps,DateTimeOffset Until,string? From=null);
    private readonly Dictionary<string,Ticket> preparedActions=new(),awaitingActions=new();

    private static string DescribeStep(ActionStep step) =>
        $"{step.Call.Plugin} / {step.Call.Server} / {step.Call.Tool} · {(step.Profile==""?"默认配置":step.Profile)} · {step.Target}"+
        (step.FileHash==null?"":" · 文件 SHA-256 "+step.FileHash);

    private static string StepFocus(ActionStep step)
    {
        if(step.Call.Plugin==Platform)return step.Target;
        var args=step.Call.Arguments;
        var values=new List<string>();
        if(step.Profile!="")values.Add(step.Profile);
        if(step.Target.StartsWith("信令服务器 ") || step.Target.StartsWith("发布仓库 "))
            values.Add(step.Target.Split(" · ",2)[0]);
        foreach(var key in new[]{"target","action","version","repository","repo","path","file","item","mode","dryRun"})
            if(args[key] is JsonValue val)values.Add(key+"="+val.ToString());
        if(step.Profile=="" && !step.Target.StartsWith("信令服务器 "))values.Insert(0,step.Call.Plugin);
        var text=DiagnosticText.EngineMessage(string.Join(" · ",values));
        return text.Length<=160?text:text[..(char.IsHighSurrogate(text[158])?158:159)]+"…";
    }

    private static UserConfirmationRequest ActionCard(Ticket plan,AgentWindow caller)
    {
        var fields=new List<ConfirmationField>{new("项目",plan.Project,true),new("窗口","@"+caller.Name)};
        foreach(var step in plan.Steps)
            fields.Add(new($"{fields.Count-1} · "+(step.Right==null?"待授权":"已允许"),DescribeStep(step),true,"step",step.Call.Tool,StepFocus(step)));
        fields.Add(new("计划 SHA-256",plan.Digest,true,"audit"));
        fields.Add(new("有效期",plan.Until.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz")));
        int count=plan.Steps.Count(s=>s.Right==null);
        return new(ConfirmationKind,"确认操作计划",$"共 {plan.Steps.Length} 步，本次需授权 {count} 项。按顺序执行，失败即停，已完成的操作不回滚。",
            ConfirmLabel:"仅允许本次",RejectLabel:"拒绝",Fields:[..fields])
            {CanRemember=count>0 && plan.Steps.Where(s=>s.Right==null).All(s=>s.Enabled),
             Operation=new(CollaborationTools.ActionPlan,null,true,null)};
    }

    private static JsonObject Receipt(WorkbenchStore.ActionRun run)
    {
        var result=new JsonObject {["status"]=run.Status=="pending"?"awaiting_user":run.Status,["sha256"]=run.Digest};
        if(run.Card!=null)result["confirmationId"]=run.Card;
        return result;
    }

    private static void Recheck(WorkbenchStore db,Ticket plan)
    {
        if(plan.Until<=DateTimeOffset.UtcNow)throw Changed();
        foreach(var step in plan.Steps)
            if(CheckStep(db,plan.Grant,step.Call,step.Schema)!=step)throw Changed();
    }

    private void CheckQueue(string window)
    {
        if(awaitingActions.Count+pending.Count>=32 ||
            awaitingActions.Values.Count(p=>p.Window==window)+pending.Values.Count(p=>p.Window==window)>=16)
            throw new WorkbenchError("待审批已满，请先处理原卡",WorkbenchFailure.Conflict);
    }

    private JsonObject ActionPreview(Ticket ticket,UserConfirmationRequest card,string[]? releaseAsk=null)
    {
        var now=DateTimeOffset.UtcNow;
        foreach(var map in new[]{preparedActions,awaitingActions})
            foreach(var expired in map.Where(x=>x.Value.Until<=now).Select(x=>x.Key).ToArray())
                map.Remove(expired);
        if(preparedActions.Count>=64)preparedActions.Remove(preparedActions.Keys.First());
        string key=Guid.NewGuid().ToString("N");
        preparedActions.Add(key,ticket);
        return new(){["status"]="preview",["planId"]=key,["sha256"]=ticket.Digest,["project"]=ticket.Project,
            ["window"]=ticket.Window,["expiresAt"]=ticket.Until,["resumeFrom"]=ticket.From,
            ["steps"]=JsonSerializer.SerializeToNode(card.Fields!.Where(f=>f.Role=="step").Select((f,i)=>new {
                index=i+1,operation=f.Value,ask=releaseAsk==null ? ticket.Steps[i].Right==null : releaseAsk.Contains(f.StepTool)}))};
    }

    private async Task<JsonObject> ActionPlan(string grant,JsonObject input,CancellationToken ct)
    {
        string id=(string)input["requestId"]!;
        if(id.Length is <8 or >64 || id.Any(c=>!char.IsAsciiLetterOrDigit(c) && c!='-' && c!='_'))
            throw new WorkbenchError("请提供 8–64 位唯一请求编号");
        if(new[]{"steps","planId","resumeFrom"}.Count(input.ContainsKey)>1)
            throw new WorkbenchError("提交时仅传原请求编号和计划编号，不可重新指定步骤");
        string? from=input.ContainsKey("resumeFrom")?WorkbenchInput.Id((string?)input["resumeFrom"]):null;
        Flow? prior=null;
        AgentWindow w;
        string request,project;
        using(var db=new WorkbenchStore(startup.Root))
        {
            w=db.Caller(grant);
            if(db.DedicatedReader(w.Id))throw new WorkbenchError("审阅窗口不可使用操作计划",WorkbenchFailure.Forbidden);
            request=Fingerprint(new {w.Id,w.Project,w.TopicId,requestId=id});
            project=db.RegisteredProject(db.LogicalProject(w.Project));
            if(db.FindAction(request) is {} old)
            {
                if(input.ContainsKey("steps") || from!=null)throw new WorkbenchError("请求编号已使用，请查询原任务",WorkbenchFailure.Conflict);
                return Receipt(old);
            }
        }
        Call[]? calls=null;
        if(from!=null)
        {
            lock(vault.LaunchGate)
            {
                using var db=new WorkbenchStore(startup.Root);
                prior=Remaining(db,grant,from);
                if(prior.Release!=null)return ResumeRelease(db,prior,request);
                calls=prior.Action!.Steps.Skip(prior.Done).Select(s=>s.Call).ToArray();
            }
        }
        else if(input["steps"] is JsonArray items)
        {
            if(items.Count is <1 or >8 || JsonSerializer.SerializeToUtf8Bytes(items).Length>16384)
                throw new WorkbenchError("计划需 1–8 步，合计最多 16 KiB");
            calls=items.Select(item=>ReadStep(item!.AsObject())).ToArray();
        }
        if(calls!=null)
        {
            using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(45));
            var steps=await InspectActions(grant,calls,limit.Token);
            if(prior!=null && !steps.SequenceEqual(prior.Action!.Steps.Skip(prior.Done)))throw Changed();
            var ticket=new Ticket(grant,w.Id,w.TopicId,project,request,Fingerprint(steps),steps,
                prior?.Until??DateTimeOffset.UtcNow.AddMinutes(10),from);
            lock(vault.LaunchGate)return ActionPreview(ticket,ActionCard(ticket,w));
        }
        if(input["planId"]==null)throw new WorkbenchError("找不到已提交的任务",WorkbenchFailure.NotFound);
        var token=WorkbenchInput.Id((string?)input["planId"]);
        Ticket plan;
        string card;
        lock(vault.LaunchGate)
        {
            using var db=new WorkbenchStore(startup.Root);
            if(db.FindAction(request) is {} old)return Receipt(old);
            if(!preparedActions.TryGetValue(token,out var preview) || preview.Grant!=grant || preview.Request!=request)
                throw Changed();
            plan=preview;
            if(plan.From!=null)
            {
                prior=Remaining(db,grant,plan.From);
                if(prior.Release!=null)
                {
                    preparedActions.Remove(token);
                    return ResumeRelease(db,prior,request,plan);
                }
            }
            Recheck(db,plan);
            bool ask=prior!=null || plan.Steps.Any(s=>s.Right==null);
            if(ask)CheckQueue(w.Id);
            var req=ActionCard(plan,w);
            card=db.StartAction(grant,request,plan.Digest,prior==null?req:Continuation(req,prior),!ask)!;
            if(prior!=null)prior.Retried=true;
            preparedActions.Remove(token);
            if(ask)
            {
                awaitingActions.Add(card,plan);
                events.Changed();
                return new(){["status"]="awaiting_user",["confirmationId"]=card,["sha256"]=plan.Digest};
            }
        }
        return await Automatic(new(card,plan,null),ct);
    }
}
