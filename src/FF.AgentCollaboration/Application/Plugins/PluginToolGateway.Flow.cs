using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Shared;

namespace FF.AgentCollaboration.Application;

internal sealed partial class PluginToolGateway
{
    private readonly Dictionary<string,Flow> flows=new();

    private sealed class Flow(string id,Ticket? action,Pending? release)
    {
        public string Id=>id;
        public Ticket? Action=>action;
        public Pending? Release=>release;
        public string Topic=>action?.Topic??release!.Topic;
        public string Grant=>action?.Grant??release!.Grant;
        public DateTimeOffset Until=>action?.Until??release!.Expiry;
        public readonly string[] Tools=action?.Steps.Select(s=>s.Call.Tool).ToArray()??
            release!.Call.Arguments["steps"]!.ToString().Split(',');
        public int Done {get;private set;}
        public bool Dispatched {get;private set;}
        public bool Stopping,Finished,Retried;
        public JsonObject? Response;
        public readonly JsonArray Results=[];

        public void Dispatch()
        {
            lock(this)
            {
                if(Stopping)throw new WorkbenchError("已终止");
                Dispatched=true;
            }
        }
        public void Complete()
        {
            lock(this) { Done++; Dispatched=false; }
        }
        public void AddResult(JsonObject result)
        {
            Results.Add(new JsonObject{["step"]=Done+1,["tool"]=Tools[Done],["reply"]=result});
            if(Results.ToJsonString().Length>3800)
                Results[^1]=new JsonObject{["step"]=Done+1,["tool"]=Tools[Done],["summary"]="回执过长，请核对原系统"};
        }

        public UserConfirmationResult Display(string text,string? state=null,int? code=null,string? output=null)
        {
            string[] rows=Tools.Select((_,i)=>i<Done?"已完成":i>Done?"未执行":
                !Finished?"进行中":Dispatched?"待核实":Stopping?"未执行":"失败").ToArray();
            return new(text,code,output,Resolution:state,StepStatuses:rows);
        }
    }

    private void BeginStep(Flow flow)
    {
        lock(flow)
        {
            if(flow.Stopping)throw new WorkbenchError("已终止");
            using var db=new WorkbenchStore(startup.Root);
            db.ActionProgress(flow.Id,flow.Display($"已完成 {flow.Done} 步，正在执行 {flow.Done+1}/{flow.Tools.Length} · {flow.Tools[flow.Done]}"));
            events.Wake();
        }
    }

    private async Task<JsonObject> Automatic(Flow flow,CancellationToken ct)
    {
        using var db=new WorkbenchStore(startup.Root);
        var card=db.FlowCard(flow.Topic,flow.Id);
        events.Changed();
        var result=await RunFlow(flow,false,ct);
        var finished=db.FinishConfirmation(card,result.ExitCode==0?"completed":"failed",result);
        events.Wake();
        var response=flow.Release!=null && flow.Response!=null?flow.Response:new JsonObject();
        response["status"]=finished.Status;
        response["confirmationId"]=flow.Id;
        response["summary"]=result.Summary;
        response["sha256"]=flow.Action?.Digest??flow.Release!.TargetDigest;
        response["output"]=result.Output;
        return response;
    }

    private async Task<UserConfirmationResult> RunFlow(Flow flow,bool remember,CancellationToken ct)
    {
        lock(vault.LaunchGate)
        {
            foreach(var id in flows.Where(x=>x.Value.Finished && (x.Value.Done==x.Value.Tools.Length || x.Value.Retried || x.Value.Until<=DateTimeOffset.UtcNow)).Select(x=>x.Key).ToArray())
                flows.Remove(id);
            flows.Add(flow.Id,flow);
        }
        string? failure=null;
        try
        {
            if(flow.Action is {} plan)
            {
                await RunActions(flow,plan,ct);
                if(remember)RememberAction(plan);
            }
            else flow.Response=await ExecutePlan(flow,flow.Release!,ct);
        }
        catch(Exception error)
        {
            failure=error is WorkbenchError e?e.Message:"执行中断，请核对实际结果";
        }
        lock(flow)
        {
            flow.Finished=true;
            int done=flow.Done,total=flow.Tools.Length;
            string output=((JsonNode?)flow.Response??flow.Results).ToJsonString(new(){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping});
            if(output.Length>4000)output="回执超过上限，请在原系统核对。";
            if(failure==null)return flow.Display($"已完成 {done}/{total} 步"+(remember?"，已记住限定目标":""),null,0,output);
            string state=flow.Stopping?"terminated":"failed";
            if(flow.Dispatched)state+="_uncertain";
            string text=flow.Stopping && !flow.Dispatched && done<total?$"已完成 {done}/{total} 步，后续未执行。":
                done==total?$"所有操作已执行，未保存授权。{failure}":
                $"{(flow.Stopping?"已终止":"执行失败")} · 已完成 {done}/{total} 步。{failure}"+
                (flow.Dispatched?"。当前步结果待核实，不可直接重试。":"。后续未执行。");
            return flow.Display(text,done<total?state:null,1,output);
        }
    }
}
