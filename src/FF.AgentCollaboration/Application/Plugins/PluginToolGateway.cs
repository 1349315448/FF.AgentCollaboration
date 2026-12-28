using System.Text;
using FF.AgentCollaboration.Infrastructure.Files;
using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Protocols;

namespace FF.AgentCollaboration.Application;

internal sealed partial class PluginToolGateway(WorkbenchStartup startup,WorkbenchEvents events,SecretVault vault,SecretMcpLaunches launches)
{
    internal const string ConfirmationKind="plugin_call";
    private sealed record Context(AgentWindow Window,string Project,ManagedPlugin Plugin,PluginBinding Binding,IReadOnlyList<SecretMetadata> Secrets);
    private sealed record Call(string Plugin,string Server,string Tool,JsonObject Arguments);
    private sealed record Pending(string Grant,string Window,string Topic,Call Call,string Revision,string? TargetDigest,DateTimeOffset Expiry,string? GrantId=null)
    {
        internal History? Cleanup {get;init;}
    }
    private readonly Dictionary<string,Pending> pending=new(StringComparer.Ordinal);
    private readonly Dictionary<string,Pending> executing=new();
    private readonly SemaphoreSlim capacity=new(4,4);
    private const int ResultLimit=48*1024;

    internal async Task<JsonObject> Run(string grant,string command,JsonObject input,CancellationToken ct)
    {
        if(command==CollaborationTools.ActionPlan) return await ActionPlan(grant,input,ct);
        string pluginId=PluginManifest.ValidateId((string?)input["pluginId"]);
        if(command==CollaborationTools.ListPluginTools)
        {
            string[] names;
            lock(vault.LaunchGate)
            {
                using var db=new WorkbenchStore(startup.Root);
                names=Resolve(db,grant,pluginId).Plugin.Manifest.Mcps!.Select(server=>server.Name).ToArray();
            }
            JsonArray tools=[];
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            foreach(string name in names)
            {
                var discovered=await Invoke(grant,pluginId,name,null,null,deadline.Token);
                foreach(var tool in (JsonArray)discovered["tools"]!) tools.Add(tool!.DeepClone());
                if(Encoding.UTF8.GetByteCount(tools.ToJsonString())>ResultLimit)
                    throw new WorkbenchError("插件工具列表超过返回上限");
            }
            return new(){["pluginId"]=pluginId,["tools"]=tools};
        }

        var arguments=(JsonObject?)input["arguments"] ?? new JsonObject();
        byte[] encoded=JsonSerializer.SerializeToUtf8Bytes(arguments);
        if(encoded.Length>16*1024) throw new WorkbenchError("插件参数超过 16 KiB");
        JsonObject frozen;
        try { frozen=JsonNode.Parse(encoded,documentOptions:new JsonDocumentOptions{MaxDepth=StdioMcpClient.JsonDepth})!.AsObject(); }
        catch(JsonException) { throw new WorkbenchError("插件参数 JSON 层级超过上限"); }
        var call=new Call(pluginId,(string)input["server"]!,(string)input["tool"]!,frozen);
        if(pluginId==ReleaseInputs.Plugin && call.Tool==CleanupTool)
            return await CleanupPlan(grant,call,ct);
        if(pluginId==ReleaseInputs.Plugin && call.Tool==ReleaseInputs.Tool)
            return await ReleasePlan(grant,call,ct);
        string revision;
        Pending expected;
        string? allowed;
        lock(vault.LaunchGate)
        {
            using var db=new WorkbenchStore(startup.Root);
            var context=Resolve(db,grant,pluginId);
            if(context.Plugin.Manifest.Profiles is {} schema && call.Server==context.Plugin.Manifest.Mcps!.Single().Name &&
                call.Tool==schema.ListTool)
                return Mask(PluginProfiles.List(schema,context.Binding,context.Window.Id,context.Project,context.Secrets,call.Arguments),
                    new SecretResponseMask([],[]));
            var server=Server(db,context,call.Server,call);
            if(PlanPlugin(context.Plugin) && ReleaseInputs.Operations.Contains(call.Tool) &&
               !(call.Tool=="publish_github_release" && (!frozen.ContainsKey("dryRun") || frozen["dryRun"]?.ToJsonString()=="true")))
                throw new WorkbenchError("请通过 release_plan 预检及提交，不能单独调用发布写操作");
            revision=Revision(context,server);
            var digest=PluginToolPolicy.TargetDigest(context.Plugin,context.Window,call.Tool,call.Arguments);
            var operation=PluginToolPolicy.Operation(context.Plugin,context.Window,server,call.Tool,call.Arguments,revision);
            allowed=db.GrantedTool(Scope(context,server,call.Tool));
            bool Same(Pending item) => item.Grant==grant && item.Revision==revision &&
                item.Call.Server==call.Server && item.Call.Plugin==call.Plugin && item.Call.Tool==call.Tool &&
                JsonNode.DeepEquals(item.Call.Arguments,call.Arguments);
            if(executing.FirstOrDefault(p=>Same(p.Value)).Key is string running)
                return new(){["status"]="awaiting_user",["confirmationId"]=running};
            if(allowed==null || pending.Values.Any(Same))
                return Request(db,grant,context,server,call,revision,digest,operation);
            expected=new Pending(grant,"","",call,revision,digest,default,allowed);
        }
        return await Invoke(grant,pluginId,call.Server,call,expected,ct);
    }

    private JsonObject Request(WorkbenchStore db,string grant,Context context,ManagedMcp server,Call call,string revision,string? targetDigest,PluginOperation operation)
    {
        var now=DateTimeOffset.UtcNow;
        foreach(string expired in pending.Where(pair=>pair.Value.Expiry<=now).Select(pair=>pair.Key).ToArray())
            pending.Remove(expired);
        var approval=new Pending(grant,context.Window.Id,context.Window.TopicId,call,revision,targetDigest,now.AddMinutes(10));
        string? id=pending.FirstOrDefault(pair=>pair.Value.Grant==grant && pair.Value.Revision==revision &&
            pair.Value.Call.Plugin==call.Plugin && pair.Value.Call.Server==call.Server && pair.Value.Call.Tool==call.Tool &&
            pair.Value.TargetDigest==targetDigest && JsonNode.DeepEquals(pair.Value.Call.Arguments,call.Arguments)).Key;
        if(id==null)
        {
            if(pending.Count>=32 || pending.Values.Count(item=>item.Window==context.Window.Id)>=16)
                throw new WorkbenchError("插件待审批已满（每窗口 16 项，工作台共 32 项）。请等待用户处理已有卡片后再发，勿连续重试。",WorkbenchFailure.Conflict);
            var fields=PluginToolPolicy.Fields(context.Plugin,context.Window,server,call.Tool,call.Arguments,targetDigest,approval.Expiry);
            bool planOnly=PlanPlugin(context.Plugin)&&ReleaseInputs.Operations.Contains(call.Tool);
            bool remember=!planOnly && db.OperationsEnabled(context.Project,call.Plugin);
            id=db.RequestUserConfirmation(grant,null,null,null,(_,_,_)=>new(ConfirmationKind,"确认插件操作",
                planOnly ? "仅允许本次预检。长期授权请使用插件管理。" : remember ? "请核对本次调用的参数和目标。" : "始终允许已关闭，批准后执行一次。",
                ConfirmLabel:remember?"仅允许本次":"确认并执行",RejectLabel:"拒绝",Fields:fields,PluginId:call.Plugin){CanRemember=remember,Operation=operation}).Id;
            pending.Add(id,approval);
            events.Changed();
        }
        return new(){["status"]="awaiting_user",["confirmationId"]=id};
    }

    internal void Reject(string id)
    {
        lock(vault.LaunchGate) { pending.Remove(id); awaitingActions.Remove(id); }
    }

    internal async Task<UserConfirmationResult> ExecuteApproved(UserConfirmation card,bool remember=false)
    {
        if(card.Request.Operation?.Tool==CollaborationTools.ActionPlan && card.Request.PluginId==null)
            return await ApproveAction(card,remember);
        Pending approval;
        lock(vault.LaunchGate)
        {
            if(!pending.Remove(card.Id,out var saved) || saved.Expiry<=DateTimeOffset.UtcNow ||
                saved.Window!=card.Requester || saved.Topic!=card.Topic)
                throw new WorkbenchError("插件调用确认已过期，请重新发起",WorkbenchFailure.Conflict);
            approval=saved;
            executing.Add(card.Id,saved);
        }
        try
        {
            if(approval.Call.Plugin==ReleaseInputs.Plugin && approval.Call.Tool==ReleaseInputs.Tool)
                return await RunFlow(new(card.Id,null,approval),false,CancellationToken.None);
            if(approval.Cleanup is {} cleanup) return await CleanApproved(approval,cleanup);
            return await CompleteApproved(card,approval,remember);
        }
        finally { lock(vault.LaunchGate) executing.Remove(card.Id); }
    }

    private async Task<UserConfirmationResult> CompleteApproved(UserConfirmation card,Pending approval,bool remember)
    {
        var call=approval.Call;
        var result=await Invoke(approval.Grant,call.Plugin,call.Server,call,approval,CancellationToken.None);
        bool failed=(bool?)result["isError"]==true;
        bool remembered=false;
        if (remember && !failed)
        {
            lock(vault.LaunchGate)
            {
                using var db=new WorkbenchStore(startup.Root);
                var context=Resolve(db,approval.Grant,call.Plugin);
                var server=Server(db,context,call.Server,call);
                if (card.Request.CanRemember && db.OperationsEnabled(context.Project,call.Plugin) && Revision(context,server)==approval.Revision)
                {
                    db.ChangePlugin(()=>SaveGrant(db,context,server,call.Tool));
                    remembered=true;
                }
            }
        }
        string output=result.ToJsonString(new JsonSerializerOptions{Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping});
        if(output.Length>4000)
            output="结果已返回，内容超过群聊回执上限";
        return new(failed?"插件报告调用失败，请按返回信息核对":remembered?"插件调用已返回，已记住此工具授权":remember?"已执行，授权状态已变，未保存长期授权":"插件调用已返回",failed?1:0,output);
    }

    private async Task<JsonObject> Invoke(string grant,string pluginId,string name,Call? call,Pending? expected,CancellationToken ct,Discovery? discovery=null,Action<JsonArray>? beforeCall=null)
    {
        if(!await capacity.WaitAsync(0,ct))
            throw new WorkbenchError("插件正在执行其他调用，请稍后再试",WorkbenchFailure.Conflict);
        bool submitted=false;
        try
        {
            var opened=Open(grant,pluginId,name,call,expected,ct,discovery);
            using var process=opened.Process;
            using var activity=opened.Activity;
            using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(ct,process.Stopped);
            var child=process.Process;
            var stderr=child.StandardError.BaseStream.CopyToAsync(Stream.Null,lifetime.Token);
            var rpc=new StdioMcpClient(child.StandardInput.BaseStream,child.StandardOutput.BaseStream);
            try
            {
                using(var handshake=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
                {
                    handshake.CancelAfter(TimeSpan.FromSeconds(5));
                    await rpc.Initialize(handshake.Token);
                }
                lifetime.CancelAfter(expected?.Cleanup!=null ? TimeSpan.FromMinutes(10) : PluginToolPolicy.Budget(call?.Tool,expected!=null));
                if(call==null)
                {
                    var catalog=await rpc.List(lifetime.Token);
                    lifetime.Token.ThrowIfCancellationRequested();
                    JsonArray entries=[];
                    foreach(var tool in catalog)
                        entries.Add(new JsonObject{["server"]=name,["name"]=tool!["name"]!.DeepClone(),
                            ["description"]=tool["description"]?.DeepClone(),["inputSchema"]=tool["inputSchema"]!.DeepClone()});
                    if(opened.ListTool is {} listTool && !entries.Any(t=>t!["name"]!.GetValue<string>()==listTool))
                        entries.Add(new JsonObject {["server"]=name,["name"]=listTool,["description"]="列出当前窗口获权的配置别名",
                            ["inputSchema"]=new JsonObject {["type"]="object",["additionalProperties"]=false}});
                    return Mask(new(){["tools"]=entries},process.Mask);
                }

                lifetime.Token.ThrowIfCancellationRequested();
                if(beforeCall!=null) beforeCall(await rpc.List(lifetime.Token));
                lifetime.Token.ThrowIfCancellationRequested();
                submitted=true;
                var reply=await rpc.Call(call.Tool,call.Arguments,lifetime.Token);
                lifetime.Token.ThrowIfCancellationRequested();
                JsonArray content=[];
                if(reply["content"] is JsonArray items)
                    foreach(var item in items.OfType<JsonObject>())
                        if((string?)item["type"]=="text" && item["text"] is JsonValue value && value.TryGetValue<string>(out _))
                            content.Add(new JsonObject{["type"]="text",["text"]=value.DeepClone()});
                return Mask(new(){["isError"]=(bool?)reply["isError"]==true,["content"]=content,
                    ["rpcError"]=reply["rpcError"]?.DeepClone(),["structuredContent"]=reply["structuredContent"]?.DeepClone()},process.Mask);
            }
            finally
            {
                await lifetime.CancelAsync();
                process.End();
                try { await stderr; }
                catch(Exception error) when(error is OperationCanceledException or IOException) { }
            }
        }
        catch(InvalidDataException error)
        {
            throw new WorkbenchError(submitted?$"{error.Message}，请核对实际结果":error.Message,WorkbenchFailure.Conflict);
        }
        catch(Exception error) when(error is OperationCanceledException or IOException or JsonException or
            InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            throw new WorkbenchError(submitted ? "插件回执未确认，请核对实际结果" :
                "插件启动、协议或调用已中断，请检查配置与工具状态",WorkbenchFailure.Conflict);
        }
        finally { capacity.Release(); }
    }

    private (SecretMcpLaunches.PluginProcess Process,IDisposable? Activity,string? ListTool) Open(string grant,string pluginId,string name,Call? call,Pending? expected,CancellationToken ct,Discovery? discovery=null)
    {
        lock(vault.LaunchGate)
        {
            ct.ThrowIfCancellationRequested();
            using var db=new WorkbenchStore(startup.Root);
            var context=discovery==null ? Resolve(db,grant,pluginId) : Resolve(db,db.Window(discovery.Window),pluginId);
            var server=discovery==null ? Server(db,context,name,call) : ForProfile(db,context,name,discovery.Profile);
            if(discovery!=null && Revision(context,server,true)!=discovery.Revision)
                throw Changed();
            PluginArchive.VerifyInstalled(db.DataDirectory,context.Plugin);
            if (expected?.GrantId is string granted && db.GrantedTool(Scope(context,server,call!.Tool))!=granted)
                throw new WorkbenchError("长期授权已撤销，请重新发起",WorkbenchFailure.Forbidden);
            if(expected!=null && (Revision(context,server)!=expected.Revision ||
                expected.TargetDigest!=PluginToolPolicy.TargetDigest(context.Plugin,context.Window,call!.Tool,call.Arguments) ||
                expected.Expiry!=default && (expected.Expiry<=DateTimeOffset.UtcNow ||
                    expected.Window!=context.Window.Id || expected.Topic!=context.Window.TopicId)))
                throw new WorkbenchError("插件、权限、密钥或目标已变更，请重新发起",WorkbenchFailure.Conflict);
            if(pluginId==ReleaseInputs.Plugin && call?.Tool==CleanupTool)
                server=CleanupServer(db,context,server,expected);
            var process=launches.OpenPlugin(db,context.Window,grant,context.Project,server);
            var activity=call==null ? null : events.WindowActivity.BeginPlugin(context.Window.Id,WorkbenchStore.Hash(grant));
            return (process,activity,context.Plugin.Manifest.Profiles?.ListTool);
        }
    }

    private static Context Resolve(WorkbenchStore db,string grant,string id) => Resolve(db,db.Caller(grant),id);

    private static Context Resolve(WorkbenchStore db,AgentWindow window,string id)
    {
        SecretVault.CheckWindow(db,window);
        string project=db.RegisteredProject(db.LogicalProject(window.Project));
        var plugin=db.FindPlugin(id) ?? throw new WorkbenchError("找不到插件",WorkbenchFailure.NotFound);
        var binding=PluginProjection.Binding(plugin,project);
        if(!PluginProjection.Allows(binding,window))
            throw new WorkbenchError("当前窗口未获该插件授权",WorkbenchFailure.Forbidden);
        if(plugin.Manifest.Profiles?.UsesVault==true || plugin.Manifest.Mcps!.Any(server=>server.UsesVault))
            SecretVault.RequireAgent(db,window,access:true);
        var secrets=db.Secrets();
        if(!PluginProjection.Status(plugin.Manifest,binding!,secrets,project).Ready)
            throw new WorkbenchError("插件待补全密钥或环境配置",WorkbenchFailure.Conflict);
        return new(window,project,plugin,binding!,secrets);
    }

    private static ManagedMcp Server(WorkbenchStore db,Context context,string name,Call? call=null)
    {
        var mcp=context.Plugin.Manifest.Mcps!.SingleOrDefault(item=>item.Name==name)
            ?? throw new WorkbenchError("找不到该插件服务",WorkbenchFailure.NotFound);
        var server=PluginProjection.Server(db,context.Plugin,context.Binding,mcp);
        return context.Plugin.Manifest.Profiles is {} schema && call!=null
            ? PluginProfiles.Select(db,schema,server,context.Binding,context.Window.Id,context.Project,context.Secrets,call.Arguments)
            : server;
    }

    internal WorkbenchStore.ToolGrant[] Grants(SecretPage? page)
    {
        vault.RequirePage(page);
        lock(vault.LaunchGate)
        {
            using var db=new WorkbenchStore(startup.Root);
            return ValidGrants(db);
        }
    }

    private static WorkbenchStore.ToolGrant[] ValidGrants(WorkbenchStore db)
    {
        var contexts=new Dictionary<(string,string),Context>();
        return db.ToolGrants().Concat(db.TargetGrants()).Where(item=>{
            try
            {
                if(item.PluginId==Platform)
                    return item.TargetRevision==PlatformRevision(db.Window(item.WindowId),item.Project);
                var key=(item.WindowId,item.PluginId);
                if(!contexts.TryGetValue(key,out var context))
                    contexts[key]=context=Resolve(db,db.Window(item.WindowId),item.PluginId);
                var server=ForProfile(db,context,item.Server,item.Profile);
                return item.TargetRevision!=null ? item.TargetRevision==TargetRevision(db,context,server) :
                    Scope(context,server,item.Tool)==item.ScopeHash;
            }
            catch(WorkbenchError) { return false; } // Disabled, unbound or missing prerequisite.
        }).ToArray();
    }

    internal void Forget(SecretPage? page,string id)
    {
        vault.RequirePage(page);
        lock(vault.LaunchGate)
        {
            using var db=new WorkbenchStore(startup.Root);
            db.ForgetTool(WorkbenchInput.Id(id));
        }
    }

    private static string Scope(Context context,ManagedMcp server,string tool) =>
        ScopeKey(context.Window.Id,context.Plugin.Manifest.Id,server.Name,tool,Revision(context,server,true));

    private static string ScopeKey(string id,string plugin,string server,string tool,string revision) =>
        WorkbenchStore.Hash(JsonSerializer.Serialize(new {Id=id,plugin,Name=server,tool,revision}));

    private static string Revision(Context context,ManagedMcp server,bool persistent=false)
    {
        var secrets=server.Env.OrderBy(pair=>pair.Key,StringComparer.Ordinal).Where(pair=>SecretReference.IsReference(pair.Value))
            .Select(pair=>SecretVault.Effective(context.Secrets,context.Project,SecretReference.Parse(pair.Value!).Alias))
            .Select(secret=>new {secret!.Id,secret.Revision,secret.Kind});
        var revision=JsonSerializer.Serialize(new {context.Window.Project,logicalProject=context.Project,
            context.Window.TopicId,session=persistent?null:context.Window.Session,context.Window.Approval,
            context.Plugin.Package,context.Plugin.Sha256,Binding=context.Binding with {Profiles=null},secrets});
        // 单套配置的摘要已包含绑定代次和密钥版本，不将其他配置内容复制到待批记录中。
        return context.Plugin.Manifest.Profiles!=null
            ? WorkbenchStore.Hash(revision+server.Env.GetValueOrDefault(PluginProfiles.ScopeVariable)) : revision;
    }

    private static JsonObject Mask(JsonObject value,SecretResponseMask mask)
    {
        var input=JsonSerializer.SerializeToElement(value);
        using var output=new MemoryStream();
        using(var writer=new Utf8JsonWriter(output)) SecretMcpLaunches.Redact(input,writer,mask,preserveEnvelope:false);
        if(output.Length>ResultLimit) throw new InvalidDataException("插件结果超过 48 KiB");
        return JsonNode.Parse(output.GetBuffer().AsSpan(0,(int)output.Length))!.AsObject();
    }
}
