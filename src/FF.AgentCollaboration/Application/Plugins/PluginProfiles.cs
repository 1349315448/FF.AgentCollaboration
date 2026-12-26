using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Application;

internal static class PluginProfiles
{
    internal const string ScopeVariable="FF_PROFILE_SCOPE";
    internal const string AliasVariable="FF_PROFILE_ALIAS";

    internal static PluginProfile[]? Validate(WorkbenchStore db,PluginManifest manifest,string? project,
        PluginProfile[]? entries,string[]? pluginWindows,PluginProfile[]? saved)
    {
        if(entries==null) return null;
        if(manifest.Profiles is not {} schema || project==null || entries.Length>64)
            throw new WorkbenchError("仅项目插件可配置多套参数，每个项目最多 64 套");
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var secrets=db.Secrets();
        var windows=new HashSet<string>(StringComparer.Ordinal);
        return entries.Select(item=>{
            if(item==null || item.Values==null || item.AllowedWindows==null || item.AllowedWindows.Length>256)
                throw new WorkbenchError("请检查配置内容和授权窗口");
            string alias=WorkbenchInput.Text(item.Alias,"配置别名",64);
            if(!Regex.IsMatch(alias,@"\A[\p{L}\p{Nd}_. -]+\z") || !names.Add(alias))
                throw new WorkbenchError("配置别名不能重复，仅支持文字、数字、空格、点、下划线和短横线");
            var allowed=item.AllowedWindows.Select(WorkbenchInput.Id).Distinct().ToArray();
            var prior=saved?.FirstOrDefault(row=>row.Alias==alias);
            ValidateValues(schema,item);
            foreach(var field in schema.Fields.Where(f=>f.Type=="secret" && item.Values.ContainsKey(f.Name)))
            {
                string id=WorkbenchInput.Id(item.Values[field.Name].GetString()!);
                if(Secret(secrets,project,id,field.SecretKind!)!=null) continue;
                // 仅允许原样保留已删除或被同名项目项遮蔽的引用，不能借保存操作扩大授权。
                if(prior==null || allowed.Except(prior.AllowedWindows).Any() || item.Values.Count!=prior.Values.Count ||
                    item.Values.Any(p=>!prior.Values.TryGetValue(p.Key,out var old) || !JsonElement.DeepEquals(old,p.Value)))
                    throw new WorkbenchError("请选择本项目可用且类型匹配的密钥",WorkbenchFailure.Forbidden);
            }
            foreach(string windowId in allowed.Where(windows.Add))
            {
                var window=db.Window(windowId);
                SecretVault.CheckWindow(db,window);
                if(!ProjectFolders.Same(db.LogicalProject(window.Project),project))
                    throw new WorkbenchError("只能为当前项目的窗口分配配置",WorkbenchFailure.Forbidden);
            }
            return item with {Alias=alias,AllowedWindows=pluginWindows==null?allowed:allowed.Intersect(pluginWindows).ToArray()};
        }).ToArray();
    }

    internal static void ValidateValues(PluginProfileSchema schema,PluginProfile row)
    {
        if(row.Values.Keys.Except(schema.Fields.Select(f=>f.Name)).Any())
            throw new WorkbenchError("配置包含未声明字段");
        foreach(var f in schema.Fields)
        {
            if(!row.Values.TryGetValue(f.Name,out var value))
            {
                if(!f.Required) continue;
                throw new WorkbenchError($"请填写{f.Label}");
            }
            if(f.Type=="boolean" ? value.ValueKind is JsonValueKind.True or JsonValueKind.False :
                value.ValueKind==JsonValueKind.String && PluginProfileSchema.Value(value.GetString()) &&
                (f.Type!="select" || f.Options!.Contains(value.GetString()))) continue;
            throw new WorkbenchError($"{f.Label} 的类型或内容无效");
        }
    }

    private static SecretMetadata? Secret(IReadOnlyList<SecretMetadata> secrets,string project,string id,string kind)
    {
        var selected=secrets.FirstOrDefault(item=>item.Id==id && item.Kind==kind);
        return selected!=null && SecretVault.Effective(secrets,project,selected.Name)?.Id==id ? selected : null;
    }

    private static IEnumerable<PluginProfile> Visible(PluginBinding binding,string window) =>
        (binding.Profiles??[]).Where(row=>row.AllowedWindows.Contains(window));

    internal static JsonObject List(PluginProfileSchema schema,PluginBinding binding,string window,string project,
        IReadOnlyList<SecretMetadata> secrets,JsonObject arguments)
    {
        if(arguments.Count!=0) throw new WorkbenchError("列出配置不需要参数");
        var rows=Visible(binding,window).Select(row=>{
            var data=new JsonObject {["alias"]=row.Alias,["configured"]=schema.Fields.Where(f=>f.Type=="secret")
                .All(f=>row.Values.TryGetValue(f.Name,out var value)
                    ? Secret(secrets,project,value.GetString()!,f.SecretKind!)!=null : !f.Required)};
            foreach(var f in schema.Fields.Where(f=>f.Public))
                if(row.Values.TryGetValue(f.Name,out var value)) data[f.Name]=value.GetString();
            return data;
        });
        return new(){["isError"]=false,["content"]=new JsonArray(new JsonObject{
            ["type"]="text",["text"]=JsonSerializer.Serialize(rows,new JsonSerializerOptions{
                Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping})})};
    }

    internal static ManagedMcp Select(WorkbenchStore db,PluginProfileSchema schema,ManagedMcp server,
        PluginBinding binding,string window,string project,IReadOnlyList<SecretMetadata> secrets,JsonObject args)
    {
        if(args[schema.Argument] is not JsonValue name || !name.TryGetValue<string>(out var alias) ||
            Visible(binding,window).SingleOrDefault(row=>row.Alias==alias) is not {} row)
            throw new WorkbenchError("配置不存在或当前窗口未获授权",WorkbenchFailure.Forbidden);
        ValidateValues(schema,row);
        var revisions=new List<string>();
        foreach(var f in schema.Fields)
        {
            if(!row.Values.TryGetValue(f.Name,out var value)) continue;
            if(f.Type!="secret")
            {
                server.Env.Add(f.Variable,f.Type=="boolean"?value.GetRawText():value.GetString());
                continue;
            }
            var secret=Secret(secrets,project,value.GetString()!,f.SecretKind!)
                ?? throw new WorkbenchError("此配置的密钥不可用，请在插件管理中重新绑定",WorkbenchFailure.Conflict);
            revisions.Add(secret.Revision);
            server.Env.Add(f.Variable,(secret.Kind=="file"?"${secretFile:":"${secret:")+secret.Name+"}");
        }
        // 预览票据和审批必须在同一权限代次、同一包、同一配置与密钥版本下执行。
        server.Env.Add(ScopeVariable,WorkbenchStore.Hash(JsonSerializer.Serialize(new {
            project,window,permission=db.SecretAccessRevision(window),server.Plugin,binding.McpRevision,row,revisions
        })));
        server.Env.Add(AliasVariable,row.Alias);
        return server;
    }
}
