using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Application;

internal sealed partial class PluginToolGateway
{
    private const string CleanupTool="clean_github_releases";
    private sealed record Removal(string Tag,long Id,int Assets,long Bytes,int Mac);
    private sealed record History(string Scope,string Digest,string Repository,Removal[] Rows,DateTimeOffset Until);
    private readonly Dictionary<string,History> histories=new();

    private static string HistoryScope(WorkbenchStore db,Context context,ManagedMcp server,string grant,JsonObject args)
    {
        if(context.Plugin.Manifest.Version is not ("1.3.0" or "1.3.1") || server.Name!=ReleaseInputs.Server ||
           args.Any(p=>p.Key is not ("workbenchMin" or "signalingMin" or "planId") ||
                       p.Value is not JsonValue v || !v.TryGetValue<string>(out _)))
            throw new WorkbenchError("请使用配套发布插件 1.3.0 或 1.3.1，仅传最低保留版本和可选 planId");
        return Fingerprint(new {grant,context.Window.Id,revision=Revision(context,server),
            access=db.SecretAccessRevision(context.Window.Id),workbench=args["workbenchMin"],signaling=args["signalingMin"]});
    }

    // Only the process launched from a consumed confirmation gets the snapshot. Never a tool argument.
    private static ManagedMcp CleanupServer(WorkbenchStore db,Context context,ManagedMcp server,Pending? approval)
    {
        if(approval==null) throw Changed();
        VerifyReleaseCode(db.DataDirectory,context.Plugin);
        var args=approval.Call.Arguments;
        string scope=HistoryScope(db,context,server,approval.Grant,args);
        if(approval.Cleanup is not {} history)
        {
            if(args.ContainsKey("planId")) throw Changed();
            return server;
        }
        if(history.Scope!=scope || history.Until<=DateTimeOffset.UtcNow) throw Changed();
        return server with {Env=new(server.Env) {["FF_APPROVED_CLEANUP"]=args["planId"]+":"+history.Digest}};
    }

    private async Task<JsonObject> CleanupPlan(string grant,Call call,CancellationToken ct)
    {
        string scope;
        Pending expected;
        lock(vault.LaunchGate)
        {
            using var db=new WorkbenchStore(startup.Root);
            var context=Resolve(db,grant,call.Plugin);
            var server=Server(db,context,call.Server,call);
            scope=HistoryScope(db,context,server,grant,call.Arguments);
            var now=DateTimeOffset.UtcNow;
            expected=new(grant,context.Window.Id,context.Window.TopicId,call,Revision(context,server),null,now.AddMinutes(10));
            foreach(var key in histories.Where(p=>p.Value.Until<=now).Select(p=>p.Key).ToArray()) histories.Remove(key);
            if(call.Arguments["planId"] is {} ticket)
            {
                var id=(string)ticket!;
                if(!histories.TryGetValue(id,out var plan) || plan.Scope!=scope) throw Changed();
                VerifyReleaseCode(db.DataDirectory,context.Plugin);
                histories.Remove(id);
                var same=pending.Concat(executing).FirstOrDefault(p=>p.Value.Expiry>now &&
                    p.Value.Cleanup?.Scope==scope && p.Value.Cleanup.Digest==plan.Digest);
                if(same.Key!=null) return new(){["status"]="awaiting_user",["confirmationId"]=same.Key};
                return QueueRelease(db,expected with {Cleanup=plan,Expiry=plan.Until},HistoryCard(plan,call.Arguments));
            }
        }
        var result=await Invoke(grant,call.Plugin,call.Server,call,expected,ct);
        var text=(string?)result["content"]?[0]?["text"];
        if(result["isError"]?.GetValue<bool>()==true || text==null)
            throw new WorkbenchError(text??"未能读取发布清单",WorkbenchFailure.Conflict);
        var data=JsonNode.Parse(text)!.AsObject();
        var rows=data["rows"]!.AsArray().Select(r=>new Removal((string)r![0]!, (long)r[1]!, (int)r[2]!, (long)r[3]!, (int)r[4]!)).ToArray();
        data["status"]="preview";
        data["columns"]=new JsonArray("tag","releaseId","assets","bytes","macAssets");
        data["assets"]=rows.Sum(r=>r.Assets);
        data["bytes"]=rows.Sum(r=>r.Bytes);
        data["macAssets"]=rows.Sum(r=>r.Mac);
        if(rows.Length==0) return data;
        var history=new History(scope,(string)data["sha256"]!,(string)data["repository"]!,rows,expected.Expiry);
        lock(vault.LaunchGate)
        {
            if(histories.Count>=64) histories.Remove(histories.Keys.First());
            var id=Guid.NewGuid().ToString("N");
            histories.Add(id,history);
            data["planId"]=id;
        }
        return data;
    }

    private static UserConfirmationRequest HistoryCard(History plan,JsonObject args)
    {
        var rows=plan.Rows;
        string Floor(string name) => args[name]?.ToString()??"全部";
        string Size(long bytes) => $"{bytes:N0} B";
        string summary=$"{plan.Repository} · 工作台保留 {Floor("workbenchMin")}，信令保留 {Floor("signalingMin")}（含本版及以上）。"+
            $"将删除 {rows.Length} 个 Release，附件 {rows.Sum(r=>r.Assets)} 个，共 {Size(rows.Sum(r=>r.Bytes))}。";
        var details=rows.Select((r,i)=>$"{i+1}. {r.Tag} · ID {r.Id} · {r.Assets} 个附件 · {Size(r.Bytes)} · Mac {r.Mac}");
        return new(ConfirmationKind,"删除 GitHub 历史发布",summary,string.Join("\n",details),
            ConfirmLabel:"确认删除",RejectLabel:"取消",PluginId:ReleaseInputs.Plugin,
            RiskNote:$"含旧 Mac 包 {rows.Sum(r=>r.Mac)} 个。删除后对应下载失效，不可撤销。保留 Git 标签和源码。");
    }

    private async Task<UserConfirmationResult> CleanApproved(Pending approval,History history)
    {
        if(!await releasing.WaitAsync(0)) throw new WorkbenchError("已有发布或清理在执行，请重新预检");
        try
        {
            var call=approval.Call;
            var response=await Invoke(approval.Grant,call.Plugin,call.Server,call,approval,CancellationToken.None);
            if(response["isError"]?.GetValue<bool>()==true || response["content"]?[0]?["text"] is not {} text)
                return new("清理回执未确认，须逐项核实，禁止重试",1);
            var result=JsonNode.Parse(text.GetValue<string>())!;
            int done=(int)result["deleted"]!;
            string? unknown=(string?)result["uncertain"];
            string? failed=(string?)result["failed"];
            int skip=done+(unknown==null && failed==null?0:1);
            string? stopped=(string?)result["stopped"];
            string summary=$"按原卡顺序已删除 {done} 项，未执行 {history.Rows.Length-skip} 项。";
            if(failed!=null) summary+=$"{failed} 请求被拒绝。";
            if(unknown!=null) summary+=$"{unknown} 结果不明，请先核实。";
            if(stopped!=null) summary+=$"已停止，{stopped}。禁止盲目重试。";
            string Tags(IEnumerable<Removal> rows)=>string.Join(", ",rows.Select(r=>r.Tag));
            var output=$"已删除 {Tags(history.Rows.Take(done))}\n未执行 {Tags(history.Rows.Skip(skip))}";
            return new(summary,stopped==null?0:1,output.Length<=4000?output:"请按原卡序号核对各项");
        }
        finally { releasing.Release(); }
    }
}
