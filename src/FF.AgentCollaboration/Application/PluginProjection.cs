using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Application;

internal sealed record PluginReadiness(string[] MissingSecrets,string[] MissingEnv)
{
    public bool Ready => MissingSecrets.Length==0 && MissingEnv.Length==0;
}

internal static class PluginProjection
{
    internal static PluginBinding? Binding(ManagedPlugin? plugin,string project) =>
        plugin?.Bindings.FirstOrDefault(b=>b.ProjectPath!=null && ProjectFolders.Same(b.ProjectPath,project))
        ?? plugin?.Bindings.FirstOrDefault(b=>b.Scope=="global");

    private static PluginMcpOrigin? Origin(ManagedPlugin? plugin,PluginBinding? binding) =>
        plugin==null || binding==null ? null : new(plugin.Manifest.Id,plugin.Package,binding.McpRevision);

    internal static bool BindingChanged(ManagedPlugin? before,ManagedPlugin? after,string project) =>
        Origin(before,Binding(before,project))!=Origin(after,Binding(after,project));

    internal static bool Allows(PluginBinding? binding,AgentWindow window) =>
        binding is {Enabled:true} && (binding.AllowedWindows==null || binding.AllowedWindows.Contains(window.Id));

    internal static string Alias(PluginBinding binding,string name) => binding.Secrets.GetValueOrDefault(name,name);
    internal static string Env(PluginBinding binding,PluginEnvironment item) =>
        binding.Environment.GetValueOrDefault(item.Name,item.DefaultValue??"");

    internal static PluginReadiness Status(PluginManifest manifest,PluginBinding binding,
        IReadOnlyList<SecretMetadata> secrets,string? project) => new(
        manifest.RequiredSecrets!.Where(item=>SecretVault.Effective(secrets,project,Alias(binding,item.Name))?.Kind!=item.Kind)
            .Select(item=>item.Name).ToArray(),
        manifest.RequiredEnv!.Where(item=>!item.Optional && string.IsNullOrWhiteSpace(Env(binding,item)))
            .Select(item=>item.Name).ToArray());

    internal static ManagedMcp Server(WorkbenchStore db,ManagedPlugin plugin,PluginBinding binding,ManagedMcp mcp)
    {
        string package=PluginArchive.PackagePath(db.DataDirectory,plugin);
        string data=PluginArchive.DataPath(db.DataDirectory,plugin.Manifest.Id);
        if(!Directory.Exists(package) || !Directory.Exists(data))
            throw new WorkbenchError("插件文件不完整，请重新安装",WorkbenchFailure.Conflict);
        return mcp with
        {
            Plugin=Origin(plugin,binding),
            Command=Expand(mcp.Command!,plugin.Manifest,binding,package,data),
            Args=mcp.Args.Select(arg=>Expand(arg,plugin.Manifest,binding,package,data)).ToArray(),
            Env=mcp.Env.ToDictionary(pair=>pair.Key,pair=>(string?)Expand(pair.Value!,plugin.Manifest,binding,package,data))
        };
    }

    private static string Expand(string value,PluginManifest manifest,PluginBinding binding,string package,string data)
    {
        if(SecretReference.IsReference(value))
        {
            var reference=SecretReference.Parse(value);
            string canonical=manifest.RequiredSecrets!.Single(item=>item.Name.Equals(reference.Alias,StringComparison.OrdinalIgnoreCase)).Name;
            string prefix=reference.Kind=="file"?"${secretFile:":"${secret:";
            return prefix+Alias(binding,canonical)+"}";
        }
        if(value.StartsWith("${env:",StringComparison.Ordinal))
            return Env(binding,manifest.RequiredEnv!.Single(item=>item.Name==value[6..^1]));
        foreach(var (token,root) in new[]{("${pluginDir}",package),("${pluginDataDir}",data)})
            if(value==token || value.StartsWith(token+"/",StringComparison.Ordinal))
            {
                string path=value==token?root:Path.Combine(root,value[(token.Length+1)..]);
                TopicArchive.CheckPath(path);
                return path;
            }
        return value;
    }
}
