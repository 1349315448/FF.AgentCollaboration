using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Application;

// Connection data stays in the project binding. Only one reference reaches the stdio launcher.
internal static class DatabaseConnections
{
    internal static DatabaseConnection[]? Validate(WorkbenchStore db,PluginManifest manifest,string? project,
        DatabaseConnection[]? entries,string[]? pluginWindows,DatabaseConnection[]? saved)
    {
        if(entries==null) return null;
        if(!manifest.DynamicConnections || project==null || entries.Length>64)
            throw new WorkbenchError("仅 DatabaseTools 项目配置支持连接，每个项目最多 64 条");
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var secrets=db.Secrets();
        var windows=new HashSet<string>(StringComparer.Ordinal);
        return entries.Select(item=>{
            if(item==null || item.Driver is not ("MSSQL" or "PGSQL" or "MYSQL" or "SQLITE") ||
                item.AllowedWindows==null || item.AllowedWindows.Length>256)
                throw new WorkbenchError("请选择有效驱动和连接授权范围");
            string alias=WorkbenchInput.Text(item.Alias,"连接别名",64);
            if(!Regex.IsMatch(alias,@"\A[\p{L}\p{Nd}_. -]+\z") || !names.Add(alias))
                throw new WorkbenchError("连接别名不能重复，仅支持文字、数字、空格、点、下划线和短横线");
            string id=WorkbenchInput.Id(item.SecretId);
            var allowed=item.AllowedWindows.Select(WorkbenchInput.Id).Distinct().ToArray();
            if(Secret(secrets,project,id)==null)
            {
                // Only retain a deleted or shadowed key on its saved row. Never extend its grants.
                var key=secrets.FirstOrDefault(s=>s.Id==id);
                var prior=saved?.FirstOrDefault(row=>row.Alias==alias && row.Driver==item.Driver && row.SecretId==id);
                if(key is not (null or {Kind:"text",ProjectPath:null}) || prior==null || allowed.Except(prior.AllowedWindows).Any())
                    throw new WorkbenchError("请选择本项目可用的文本密钥",WorkbenchFailure.Forbidden);
            }
            foreach(string windowId in allowed.Where(windows.Add))
            {
                var window=db.Window(windowId);
                SecretVault.CheckWindow(db,window);
                if(!ProjectFolders.Same(db.LogicalProject(window.Project),project))
                    throw new WorkbenchError("只能为当前项目的窗口分配连接",WorkbenchFailure.Forbidden);
            }
            return item with {Alias=alias,SecretId=id,AllowedWindows=pluginWindows==null?allowed:allowed.Intersect(pluginWindows).ToArray()};
        }).ToArray();
    }

    // Only migrate slots actually referenced by the old package. A vault key's name never selects a driver.
    internal static PluginBinding[] Upgrade(WorkbenchStore db,ManagedPlugin prior)
    {
        var legacy=prior.Manifest.Mcps!.SingleOrDefault(server=>server.Name=="database-tools");
        if(legacy==null) return [];
        var windows=db.Windows();
        var secrets=db.Secrets();
        var result=new List<PluginBinding>();
        foreach(string project in db.ProjectList().Paths)
        {
            var binding=PluginProjection.Binding(prior,project);
            if(binding==null) continue;
            var allowed=windows.Where(w=>!w.DedicatedReadOnly && ProjectFolders.Same(db.LogicalProject(w.Project),project)
                && (binding.AllowedWindows==null || binding.AllowedWindows.Contains(w.Id))).Select(w=>w.Id).ToArray();
            var rows=new List<DatabaseConnection>();
            foreach(var slot in prior.Manifest.RequiredSecrets!)
            {
                if(slot.Kind!="text" || !Regex.IsMatch(slot.Name,@"\ADB_(MSSQL|PGSQL|MYSQL|SQLITE)_[A-Z][A-Z0-9_]{0,39}\z") ||
                    legacy.Env.GetValueOrDefault(slot.Name)!="${secret:"+slot.Name+"}") continue;
                var selected=SecretVault.Effective(secrets,project,PluginProjection.Alias(binding,slot.Name));
                if(selected is {Kind:"text"}) rows.Add(new(slot.Name,slot.Name.Split('_')[1],selected.Id,allowed));
            }
            result.Add(new("project",project,binding.Enabled,[],[],allowed,Guid.NewGuid().ToString("N"),rows.ToArray()));
        }
        return result.ToArray();
    }

    private static SecretMetadata? Secret(IReadOnlyList<SecretMetadata> secrets,string project,string id)
    {
        var selected=secrets.FirstOrDefault(item=>item.Id==id && item.Kind=="text");
        return selected!=null && SecretVault.Effective(secrets,project,selected.Name)?.Id==id ? selected : null;
    }

    private static IEnumerable<DatabaseConnection> Visible(PluginBinding binding,string window) =>
        (binding.DatabaseConnections??[]).Where(row=>row.AllowedWindows.Contains(window));

    // Metadata only. The gateway already verified the caller, project, server and vault permission.
    internal static JsonObject List(PluginBinding binding,string window,string project,IReadOnlyList<SecretMetadata> secrets,
        JsonObject arguments)
    {
        if(arguments.Count!=0) throw new WorkbenchError("列出连接不需要参数");
        var rows=Visible(binding,window).Select(row=>new {
            alias=row.Alias,driver=row.Driver,configured=Secret(secrets,project,row.SecretId)!=null
        });
        return new(){["isError"]=false,["content"]=new JsonArray(new JsonObject{
            ["type"]="text",["text"]=JsonSerializer.Serialize(rows,new JsonSerializerOptions{
                Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping})})};
    }

    internal static ManagedMcp Select(WorkbenchStore db,ManagedMcp server,PluginBinding binding,string window,
        string project,IReadOnlyList<SecretMetadata> secrets,JsonObject args)
    {
        if(args["alias"] is not JsonValue name || !name.TryGetValue<string>(out var alias) ||
            Visible(binding,window).SingleOrDefault(row=>row.Alias==alias) is not {} row)
            throw new WorkbenchError("连接不存在或当前窗口未获授权",WorkbenchFailure.Forbidden);
        var secret=Secret(secrets,project,row.SecretId)
            ?? throw new WorkbenchError("此连接的密钥不可用，请在插件管理中重新绑定",WorkbenchFailure.Conflict);
        // Bind both pending approvals and single-use previews to the actual permission lifetime.
        string scope=WorkbenchStore.Hash(JsonSerializer.Serialize(new {
            project,window,permission=db.SecretAccessRevision(window),server.Plugin,
            binding.McpRevision,row.Alias,row.Driver,secret.Id,secret.Revision
        }));
        server.Env.Add("DATABASE_TOOLS_SCOPE",scope);
        server.Env.Add("DATABASE_TOOLS_ALIAS",row.Alias);
        server.Env.Add("DATABASE_TOOLS_DRIVER",row.Driver);
        server.Env.Add("DATABASE_TOOLS_CONNECTION","${secret:"+secret.Name+"}");
        return server;
    }
}
