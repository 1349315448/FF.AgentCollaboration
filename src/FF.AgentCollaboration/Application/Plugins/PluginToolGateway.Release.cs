using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Application;

internal sealed partial class PluginToolGateway
{
    private sealed record Plan(string Digest,string[] Ask,DateTimeOffset Until);
    private readonly Dictionary<string,Plan> plans=new();
    private readonly SemaphoreSlim releasing=new(1,1);
    private static bool PlanPlugin(ManagedPlugin p) =>
        p.Manifest.Id==ReleaseInputs.Plugin && p.Manifest.Version is "1.2.0" or "1.3.0" or "1.3.1";

    // Release capabilities are host privileges. An unrelated import with a matching ID must not acquire them.
    private static void VerifyReleaseCode(string root,ManagedPlugin plugin)
    {
        PluginArchive.VerifyInstalled(root,plugin);
        string[] files=["ff-plugin.json","mcp/stdio.mjs","mcp/cache.mjs","mcp/github.mjs","mcp/manifest.mjs","mcp/server.mjs"];
        bool history=plugin.Manifest.Version is "1.3.0" or "1.3.1";
        if(history) files=[..files,"mcp/history.mjs"];
        using var digest=System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        foreach(string file in files)
        {
            string path=Path.GetFullPath(Path.Combine(PluginArchive.PackagePath(root,plugin),file));
            TopicArchive.CheckPath(path);
            using var input=ProjectFileBrowser.OpenVerified(path);
            using var text=new StreamReader(input);
            digest.AppendData(System.Text.Encoding.UTF8.GetBytes(text.ReadToEnd().Replace("\r\n","\n")));
        }
        string trusted=plugin.Manifest.Version switch {
            "1.3.1" => "E36EED096161DA2650A7BADA54E87AFFC8EBAFCC550AD033B9123D377FD818C9",
            "1.3.0" => "6DD4CC488C94909DA25C56509B92D3830DB1A9DDB06F95EEF69C545C3EB59001",
            _ => "3D5C73948BEDE19794F60DEF39608703680D90E5ACEFB55A985EA473F6E2CF85"
        };
        if(Convert.ToHexString(digest.GetHashAndReset())!=trusted)
            throw new WorkbenchError("发布插件源码未通过核对，请导入配套版本",WorkbenchFailure.Forbidden);
    }

    private static Plan Inspect(WorkbenchStore db,Context context,ManagedMcp server,string grant,ReleaseInputs files)
    {
        if(!PlanPlugin(context.Plugin) || server.Name!=ReleaseInputs.Server ||
           server.Env.GetValueOrDefault("PUBLIC_KEY_PATH")!="docs/update-public.pem") throw Changed();
        VerifyReleaseCode(db.DataDirectory,context.Plugin);
        var rights=files.Steps.Select(tool=>new {tool,id=db.GrantedTool(Scope(context,server,tool))}).ToArray();
        string digest=WorkbenchStore.Hash(JsonSerializer.Serialize(new {
            files.Digest,grant,context.Window.Id,revision=Revision(context,server),
            access=db.SecretAccessRevision(context.Window.Id),enabled=db.OperationsEnabled(context.Project,ReleaseInputs.Plugin),rights
        }));
        return new(digest,rights.Where(r=>r.id==null).Select(r=>r.tool).ToArray(),DateTimeOffset.UtcNow.AddMinutes(10));
    }

    private async Task<JsonObject> ReleasePlan(string grant,Call call,CancellationToken ct)
    {
        Context context;
        ManagedMcp server;
        lock(vault.LaunchGate)
        {
            using var db=new WorkbenchStore(startup.Root);
            context=Resolve(db,grant,call.Plugin);
            server=Server(db,context,call.Server,call);
            if(!PlanPlugin(context.Plugin)||server.Name!=ReleaseInputs.Server)throw Changed();
        }
        var files=new ReleaseInputs(context.Window.Project,server,call.Arguments);
        Flow automatic;
        lock(vault.LaunchGate)
        {
            using var db=new WorkbenchStore(startup.Root);
            var current=Resolve(db,grant,call.Plugin);
            var target=Server(db,current,call.Server,call);
            string revision=Revision(context,server);
            if(Revision(current,target)!=revision)throw Changed();
            var plan=Inspect(db,current,target,grant,files);
            foreach(var key in plans.Where(p=>p.Value.Until<=DateTimeOffset.UtcNow).Select(p=>p.Key).ToArray())plans.Remove(key);
            if(!call.Arguments.ContainsKey("planId"))
            {
                if(plans.Count>=64)plans.Remove(plans.Keys.First());
                var id=Guid.NewGuid().ToString("N");
                plans.Add(id,plan);
                return new(){["status"]="preview",["planId"]=id,["sha256"]=plan.Digest,["repository"]=files.Repo,
                    ["steps"]=JsonSerializer.SerializeToNode(files.Steps),["ask"]=JsonSerializer.SerializeToNode(plan.Ask)};
            }
            if(call.Arguments["planId"] is not JsonValue node||!node.TryGetValue<string>(out var ticket)||
               !plans.TryGetValue(ticket,out var preview)||preview.Digest!=plan.Digest)throw ReleaseInputs.Invalid();
            plans.Remove(ticket);
            var matching=pending.Concat(executing).FirstOrDefault(row=>row.Value.Grant==grant &&
                row.Value.Expiry>DateTimeOffset.UtcNow && row.Value.TargetDigest==plan.Digest);
            if(matching.Key!=null)return new(){["status"]="awaiting_user",["confirmationId"]=matching.Key};
            var expected=new Pending(grant,current.Window.Id,current.Window.TopicId,call,revision,plan.Digest,preview.Until);
            if(flows.Values.Any(f=>f.Release?.TargetDigest==plan.Digest && !f.Finished))
                throw new WorkbenchError("该发布计划已在执行",WorkbenchFailure.Conflict);
            var request=ReleaseCard(expected,current,target,files,plan);
            if(plan.Ask.Length!=0)
                return QueueRelease(db,expected,request);
            string card=db.StartAction(grant,Fingerprint(new {grant,ticket}),plan.Digest,request,true)!;
            automatic=new Flow(card,null,expected);
        }
        return await Automatic(automatic,ct);
    }

    private JsonObject QueueRelease(WorkbenchStore db,Pending expected,UserConfirmationRequest request)
    {
        CheckQueue(expected.Window);
        string id=db.RequestUserConfirmation(expected.Grant,null,null,null,(_,_,_)=>request).Id;
        pending.Add(id,expected);
        events.Changed();
        return new(){["status"]="awaiting_user",["confirmationId"]=id};
    }

    private static UserConfirmationRequest ReleaseCard(Pending item,Context context,ManagedMcp server,ReleaseInputs files,Plan plan)
    {
        var fields=PluginToolPolicy.Fields(context.Plugin,context.Window,server,item.Call.Tool,
            item.Call.Arguments,plan.Digest,item.Expiry).ToList();
        int i=0;
        foreach(string step in files.Steps)
            fields.Add(new($"{++i} · "+(plan.Ask.Contains(step)?"待授权":"已允许"),
                $"{step} · {files.Repo} · {files.Product} {files.Version} · {string.Join(", ",files.Rids)}",true,"step",step,$"{files.Repo} · {files.Product} {files.Version}"));
        return new(ConfirmationKind,"发布计划",$"共 {i} 步，本次需授权 {plan.Ask.Length} 项。不含部署，已完成步骤不回滚。",
            ConfirmLabel:"确认并执行",RejectLabel:"拒绝",Fields:[..fields],PluginId:item.Call.Plugin)
            {Operation=new("发布计划",null,true,null)};
    }

    private async Task<JsonObject> ExecutePlan(Flow flow,Pending pendingPlan,CancellationToken ct)
    {
        if(!await releasing.WaitAsync(0,ct))throw new WorkbenchError("已有发布计划执行中，请稍后重新预检");
        try
        {
            var (grant,window,topic,call,revision,digest,expiry,_)=pendingPlan;
            ReleaseInputs files;
            Context context;
            ManagedMcp server;
            lock(vault.LaunchGate)
            {
                using var db=new WorkbenchStore(startup.Root);
                context=Resolve(db,grant,call.Plugin);
                server=Server(db,context,call.Server,call);
                if(Revision(context,server)!=revision)throw Changed();
            }
            files=new(context.Window.Project,server,call.Arguments);
            void Check()
            {
                ct.ThrowIfCancellationRequested();
                lock(vault.LaunchGate)
                {
                    using var db=new WorkbenchStore(startup.Root);
                    var now=Resolve(db,grant,call.Plugin);
                    var mcp=Server(db,now,call.Server,call);
                    if(expiry<=DateTimeOffset.UtcNow||Inspect(db,now,mcp,grant,files).Digest!=digest)
                        throw ReleaseInputs.Invalid();
                }
            }
            var results=new JsonObject();
            foreach(string step in files.Steps)
            {
                BeginStep(flow);
                Check();
                if(step=="package_local") { flow.Dispatch(); files.Pack(Check); }
                else if(step is "sign_offline" or "sign_online"){ flow.Dispatch(); await files.Sign(step=="sign_offline",Check); }
                else
                {
                    var args=new JsonObject {["version"]=files.Version,["product"]=files.Product,["notes"]=files.Notes};
                    if(step=="git_commit_push")args["inputSha256"]=files.GitHash;
                    else
                    {
                        files.CheckFiles();
                        args["commit"]=files.Commit;
                        args["manifestSha256"]=files.ManifestHash;
                        args["dryRun"]=false;
                    }
                    var child=call with {Tool=step,Arguments=args};
                    Check();
                    var reply=await Invoke(grant,call.Plugin,call.Server,child,new(grant,window,topic,child,revision,null,expiry),ct,
                        beforeCall:_=>{ Check(); flow.Dispatch(); });
                    flow.AddResult(reply);
                    if(NeedsAttention(reply))
                    {
                        flow.Response=reply;
                        throw new WorkbenchError("发布工具报错或仍需外部确认");
                    }
                    if(reply["content"] is not JsonArray {Count:>0})throw ReleaseInputs.Invalid();
                    results[step]=reply["content"]!.DeepClone();
                    flow.Complete();
                    continue;
                }
                results[step]="完成";
                flow.AddResult(new JsonObject{["result"]="完成"});
                flow.Complete();
            }
            return new(){["status"]="completed",["sha256"]=digest,["results"]=results};
        }
        finally { releasing.Release(); }
    }
}
