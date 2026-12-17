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
    // Only reviewed query routes of this exact archive. Never trust a name or a plugin's self-declared hint.
    internal static bool CanRemember(ManagedPlugin plugin,string server,string tool) =>
        plugin.Manifest.Profiles==null && plugin.Manifest.Id=="lx-tools" && server=="lx-tools" &&
        plugin.Sha256.Equals("AE4F139168F4BFA2D07F084929BEA6DE8DD213D8BAE22ECA41199811ABF21C6E",StringComparison.OrdinalIgnoreCase) &&
        tool is "categories" or "category" or "diffusion" or "pending" or "context" or "audit-summary"
            or "members" or "member" or "buy-audits" or "buy-trace" or "transfers" or "me";

    internal static void VerifyRememberedServer(ManagedMcp server)
    {
        if (server.Command=="node" && server.Args is [var path,"mcp"] && Path.GetFileName(path)=="lx-tools.mjs")
        {
            using var script=ProjectFileBrowser.OpenVerified(path);
            if (Convert.ToHexString(SHA256.HashData(script))=="8BBFBD7068458E64C866E767CB423488A07996DD22A6A9149929F5C9DC333128")
                return;
        }
        throw new WorkbenchError("插件程序已变化，请重新安装并核对权限",WorkbenchFailure.Conflict);
    }

    // Recognize the shipped 1.0.1 archives before and after the gateway Skill change. A user ZIP can
    // reuse an ID or a tool name, but that does not give it the built-in tool's permission policy.
    private static bool Release(ManagedPlugin plugin) => plugin.Manifest.Id=="ff-workbench-release" &&
        plugin.Sha256.ToUpperInvariant() is "B28073232D4B4D90AAD5A780A089A3A4AC765B89E696C7FDF37DE8910F3A3642"
        or "FFA6FF4650E20BD0EB158CC1A5B1CF74F81B135CE875E82AE44706AB68896452";
    private static bool Signaling(ManagedPlugin plugin) => plugin.Manifest.Id=="ff-signaling-updater" &&
        plugin.Sha256.ToUpperInvariant() is "AA7A2279EF6581650B3473106045792310A36AE0C46C120AAB16D832E637AA1B"
        or "E06AF7BAC52E07CC5FC8AA1AD27DCA9052964978120AB6BB144F769DAC83200F";

    private static bool DryRun(JsonObject arguments) => !arguments.ContainsKey("dryRun") ||
        arguments["dryRun"] is JsonValue value && value.TryGetValue<bool>(out bool preview) && preview;

    internal static bool RequiresConfirmation(ManagedPlugin plugin,AgentWindow window,string server,string tool,JsonObject arguments)
    {
        if(server=="workbench-release" && Release(plugin)) return tool switch
        {
            "verify_signed_manifest" or "verify_release_urls" => false,
            "publish_github_release" or "clean_release_cache" => !DryRun(arguments),
            "prepare_release_manifest" => window.Approval!="auto" || arguments.ContainsKey("cleanOldArchives") &&
                !(arguments["cleanOldArchives"] is JsonValue clean && clean.TryGetValue<bool>(out bool remove) && !remove),
            _ => true
        };
        if(server=="signaling-updater" && Signaling(plugin)) return tool switch
        {
            "check_signaling_update" or "get_update_progress" or "check_signaling_health" => false,
            "apply_signaling_update" => !DryRun(arguments),
            _ => true
        };
        return true;
    }

    internal static TimeSpan Budget(string? tool,bool approved) => approved
        ? TimeSpan.FromMinutes(tool=="publish_github_release"?20:2)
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
        string tool,JsonObject arguments,string revision,bool remember)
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
            plugin.Manifest.Id,plugin.Sha256,server.Name,tool=remember?null:tool,revision,review,remember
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
        string display=arguments.ToJsonString(new JsonSerializerOptions{Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping});
        if(display.Length>4000) throw new WorkbenchError("待确认参数过长，请缩短后重新申请");
        fields.Add(new("参数",DiagnosticText.EngineMessage(display),true,"arguments"));
        if(digest!=null) fields.Add(new("已签清单 SHA-256",digest,true));
        fields.Add(new("有效期",expiry.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz")));
        return [..fields];
    }
}
