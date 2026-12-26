using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Shared;

namespace FF.AgentCollaboration.Application;

internal sealed partial class PluginToolGateway
{
    private const string Platform="@platform";
    private sealed record ActionStep(Call Call,string Profile,string Target,string Revision,string Session,
        string? Right,bool Enabled,string? FileHash,string Schema="");
    private static string Fingerprint(object value)=>WorkbenchStore.Hash(JsonSerializer.Serialize(value));
    private static string PlatformRevision(AgentWindow w,string project)=>
        Fingerprint(new {w.Id,w.TopicId,w.Project,w.Approval,logicalProject=project,policy=1});
    private static string TargetRevision(WorkbenchStore db,Context context,ManagedMcp server)=>
        Fingerprint(new {context.Window.Id,scope=Revision(context,server,true),permission=db.SecretAccessRevision(context.Window.Id)});

    private static Call ReadStep(JsonObject item)
    {
        string tool=(string)item["tool"]!;
        var args=item["arguments"]?.AsObject()??new JsonObject();
        if(!item.ContainsKey("pluginId"))
        {
            if(item.ContainsKey("server") || args.Count!=0 || tool is not (CollaborationTools.ListWindows or
               CollaborationTools.ListSchedules or CollaborationTools.CreateTopicCache))
                throw new WorkbenchError("仅支持已声明的当前小组操作",WorkbenchFailure.Forbidden);
            return new(Platform,"workbench",tool,args);
        }
        string id=PluginManifest.ValidateId((string?)item["pluginId"]);
        if(id==ReleaseInputs.Plugin)
            throw new WorkbenchError("打包、签署与发布请单独使用 release_plan，不得串联部署");
        if(item["server"]?.GetValue<string>() is not {Length: >0 and <=100} server ||
            tool.Length is 0 or >128 || tool.Any(char.IsControl))
            throw new WorkbenchError("请指定插件服务和操作");
        return new(id,server,tool,args);
    }

    private static ActionStep CheckStep(WorkbenchStore db,string grant,Call call,string schema="")
    {
        var w=db.Caller(grant);
        if(db.DedicatedReader(w.Id) || db.Topic(w.TopicId).Status!="active")
            throw new WorkbenchError("仅限当前活动小组的普通窗口",WorkbenchFailure.Forbidden);
        SecretVault.CheckWindow(db,w);
        string project=db.RegisteredProject(db.LogicalProject(w.Project));
        string profile="",revision=PlatformRevision(w,project),target="当前小组 "+db.Topic(w.TopicId).Name;
        string? fileHash=null;
        if(call.Plugin!=Platform)
        {
            var ctx=Resolve(db,w,call.Plugin);
            var server=Server(db,ctx,call.Server,call);
            if(ctx.Plugin.Manifest.Profiles?.ListTool==call.Tool)
                throw new WorkbenchError("请单独列出已授权配置");
            PluginArchive.VerifyInstalled(db.DataDirectory,ctx.Plugin);
            profile=ctx.Plugin.Manifest.Profiles==null?"":server.Env[PluginProfiles.AliasVariable]!;
            revision=TargetRevision(db,ctx,server);
            var op=PluginToolPolicy.Operation(ctx.Plugin,w,server,call.Tool,call.Arguments,revision);
            if(op.BatchKey==null) throw new WorkbenchError("此操作须单独确认，不能加入计划");
            if(op.ProjectFile is {} name)
                fileHash=ReleaseInputs.HashFile(new ProjectFileBrowser(w.Project).Resolve(name));
            var fields=PluginToolPolicy.Fields(ctx.Plugin,w,server,call.Tool,call.Arguments,null,DateTimeOffset.UtcNow);
            target=string.Join(" · ",fields.Skip(5).Where(f=>f.Label!="有效期").Select(f=>f.Label+" "+f.Value));
        }
        bool enabled=db.OperationsEnabled(project,call.Plugin);
        string scope=TargetKey(revision,call,schema,fileHash);
        return new(call,profile,target,revision,Fingerprint(new {scope,w.Session,grant}),
            enabled?db.TargetGrant(scope):null,enabled,fileHash,schema);
    }

    private static string TargetKey(string revision,Call call,string schema,string? fileHash)=>
        Fingerprint(new {revision,call,schema,fileHash});
    private static string TargetKey(ActionStep s)=>TargetKey(s.Revision,s.Call,s.Schema,s.FileHash);

    private static string Declaration(JsonArray catalog,Call call)
    {
        var items=catalog.OfType<JsonObject>().Where(t=>(string?)t["name"]==call.Tool).ToArray();
        if(items.Length!=1 || items[0]["inputSchema"] is not JsonObject schema || (string?)schema["type"]!="object")
            throw new WorkbenchError("工具未声明或同名冲突");
        // MCP permits unspecified keys by default. Do not reinterpret absent additionalProperties as false.
        if(schema["required"] is JsonArray required && required.Any(k=>!call.Arguments.ContainsKey((string)k!)))
            throw new WorkbenchError("工具缺少必填参数");
        foreach(var (name,value) in call.Arguments)
        {
            if(schema["properties"]?[name] is JsonObject rule && rule.ContainsKey("type"))
                AgentCommandInput.Validate(rule,value,name);
            else if(schema["properties"]?[name]==null && schema["additionalProperties"]?.ToJsonString()=="false")
                throw new WorkbenchError("工具含未声明参数");
        }
        return Fingerprint(schema);
    }

    private async Task<ActionStep[]> InspectActions(string grant,Call[] calls,CancellationToken ct)
    {
        ActionStep[] steps;
        lock(vault.LaunchGate)
        {
            using var db=new WorkbenchStore(startup.Root);
            steps=calls.Select(c=>CheckStep(db,grant,c)).ToArray();
            if(steps.Select(TargetKey).Distinct().Count()!=steps.Length)
                throw new WorkbenchError("同一计划不能重复相同操作和参数");
        }
        // Only tools/list, once per plugin service and configuration. No tools/call before admission.
        var catalogs=new Dictionary<(string,string,string),JsonArray>();
        foreach(var s in steps.Where(s=>s.Call.Plugin!=Platform))
        {
            var c=s.Call;
            var key=(c.Plugin,c.Server,s.Profile);
            if(catalogs.ContainsKey(key)) continue;
            Discovery discovery;
            lock(vault.LaunchGate)
            {
                using var db=new WorkbenchStore(startup.Root);
                var ctx=Resolve(db,grant,c.Plugin);
                var server=Server(db,ctx,c.Server,c);
                if(TargetRevision(db,ctx,server)!=s.Revision)throw Changed();
                discovery=new(ctx.Window.Id,s.Profile,Revision(ctx,server,true));
            }
            var list=await Invoke(grant,c.Plugin,c.Server,null,null,ct,discovery);
            catalogs[key]=list["tools"]!.AsArray();
        }
        lock(vault.LaunchGate)
        {
            using var db=new WorkbenchStore(startup.Root);
            return steps.Select(s=>{
                var c=s.Call;
                if(CheckStep(db,grant,c)!=s)throw Changed();
                return c.Plugin==Platform?s:CheckStep(db,grant,c,Declaration(catalogs[(c.Plugin,c.Server,s.Profile)],c));
            }).ToArray();
        }
    }
}
