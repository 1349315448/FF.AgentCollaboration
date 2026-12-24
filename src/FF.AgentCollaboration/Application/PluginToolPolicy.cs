using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Shared;

namespace FF.AgentCollaboration.Application;

internal static class PluginToolPolicy
{
    // Historical package identity is used only to validate the signed publication target.
    private static bool Release(ManagedPlugin plugin) => plugin.Manifest.Id=="ff-workbench-release" &&
        plugin.Sha256.ToUpperInvariant() is "B28073232D4B4D90AAD5A780A089A3A4AC765B89E696C7FDF37DE8910F3A3642"
        or "FFA6FF4650E20BD0EB158CC1A5B1CF74F81B135CE875E82AE44706AB68896452";
    private static bool DryRun(JsonObject arguments) => !arguments.ContainsKey("dryRun") ||
        arguments["dryRun"] is JsonValue value && value.TryGetValue<bool>(out bool preview) && preview;

    internal static TimeSpan Budget(string? tool,bool approved) => approved
        ? TimeSpan.FromMinutes(tool is "publish_github_release" or "publish_signaling_release" or "git_commit_push"?20:2)
        : TimeSpan.FromSeconds(60);

    internal static string? TargetDigest(ManagedPlugin plugin,AgentWindow window,string tool,JsonObject arguments)
    {
        if(!Release(plugin) || tool!="publish_github_release" || DryRun(arguments)) return null;
        string project=Path.GetFullPath(window.Project);
        string root=Path.Combine(project,"output");
        string dir=Path.GetFullPath((string?)arguments["directory"]??"output",project);
        string relative=Path.GetRelativePath(root,dir);
        if(relative==".." || relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal) || Path.IsPathRooted(relative))
            throw new WorkbenchError("发布目录须位于当前项目");
        string file=Path.Combine(dir,"ff-acp-update.json");
        TopicArchive.CheckPath(file);
        try
        {
            using var manifest=ProjectFileBrowser.OpenVerified(file);
            if(manifest.Length>256*1024) throw new WorkbenchError("签署清单超过上限");
            return Convert.ToHexString(SHA256.HashData(manifest));
        }
        catch(IOException) { throw new WorkbenchError("请先生成并验证已签署的发布清单"); }
    }

    internal static PluginOperation Operation(ManagedPlugin plugin,AgentWindow window,ManagedMcp server,
        string tool,JsonObject arguments,string revision)
    {
        var rule=plugin.Manifest.Profiles?.Tools?.FirstOrDefault(r=>r.Tool==tool);
        bool single=rule?.Single==true || System.Text.RegularExpressions.Regex.IsMatch(tool,
            @"(?:^|[._-])(?:execute|run|apply)[._-](?:script|batch|command)(?:$|[._-])",System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        bool review=System.Text.RegularExpressions.Regex.IsMatch(tool,
            @"(?:^|[\s._-])(?:delete|drop|remove|uninstall|publish|clean|deploy|destroy|revoke|truncate|reset|apply_signaling_update)(?:[\s._-]|$)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        string? file=null;
        if(rule?.FileArgument is {} key)
        {
            if(arguments[key] is not JsonValue input || !input.TryGetValue<string>(out var relative) ||
                rule.Extension!=null && !relative.EndsWith(rule.Extension,StringComparison.OrdinalIgnoreCase))
                throw new WorkbenchError("请指定有效的项目预览文件");
            file=PluginManifest.PortablePath(rule.Directory==null?relative:rule.Directory+"/"+relative);
            var target=new ProjectFileBrowser(window.Project).Resolve(file);
            using var verified=ProjectFileBrowser.OpenVerified(target);
        }
        string? batch=single?null:WorkbenchStore.Hash(JsonSerializer.Serialize(new {
            plugin.Manifest.Id,plugin.Sha256,server.Name,tool,revision,review
        }));
        return new(server.Name+" / "+tool,batch,review,file);
    }

    internal static ConfirmationField[] Fields(ManagedPlugin plugin,AgentWindow window,ManagedMcp server,string tool,
        JsonObject arguments,string? digest,DateTimeOffset expiry)
    {
        var fields=new List<ConfirmationField>{
            new("窗口","@"+window.Name),new("插件",$"{plugin.Manifest.Name} · {plugin.Manifest.Version}"),
            new("工具",server.Name+" / "+tool),new("工作目录",window.Project,true,"audit"),new("插件 SHA-256",plugin.Sha256,true,"audit")
        };
        if(plugin.Manifest.Profiles is {} schema)
        {
            fields.Add(new(schema.Label,server.Env[PluginProfiles.AliasVariable]!));
            foreach(var field in schema.Fields.Where(f=>f.Public))
                if(server.Env.TryGetValue(field.Variable,out var value)) fields.Add(new(field.Label,value!));
        }
        foreach(string key in new[]{"RELEASE_REPO","SIGNALING_BASE_URL"})
            if(server.Env.TryGetValue(key,out var value) && !string.IsNullOrWhiteSpace(value) && !SecretReference.IsReference(value))
                fields.Add(new(key=="RELEASE_REPO"?"发布仓库":"信令服务器",DiagnosticText.EngineMessage(value),true));
        if(tool==ReleaseInputs.Tool && plugin.Manifest.Id==ReleaseInputs.Plugin &&
           arguments["steps"]?.ToString().Contains("publish_")==true)
            fields.Add(new("发布标签",(arguments["product"]?.ToString()=="signaling"?"signaling-v":"v")+
                arguments["version"]+"（仅当 main 与计划提交一致才补建缺失标签，不覆盖已有标签）"));
        string display=arguments.ToJsonString(new JsonSerializerOptions{Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping});
        if(display.Length>4000) throw new WorkbenchError("待确认参数过长，请缩短后重新申请");
        fields.Add(new("参数",DiagnosticText.EngineMessage(display),true,"arguments"));
        if(digest!=null) fields.Add(new(tool==ReleaseInputs.Tool?"计划 SHA-256":"已签清单 SHA-256",digest,true));
        fields.Add(new("有效期",expiry.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz")));
        return [..fields];
    }
}
