using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using FF.AgentCollaboration.Shared;

namespace FF.AgentCollaboration.Domain;

internal sealed record ManagedPlugin(PluginManifest Manifest,string Revision,string Package,string Sha256,PluginBinding[] Bindings);
internal sealed record DatabaseConnection(string Alias,string Driver,string SecretId,string[] AllowedWindows);
internal sealed record PluginBinding(string Scope,string? ProjectPath,bool Enabled,
    Dictionary<string,string> Secrets,Dictionary<string,string> Environment,string[]? AllowedWindows,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? McpRevision=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] DatabaseConnection[]? DatabaseConnections=null);
internal sealed record PluginEdit(string? Revision,PluginBinding Binding);
internal sealed record PluginInstall(string PreviewId,PluginBinding? Binding);
internal sealed record PluginSecretRequest(string Topic,string? ProjectPath,string Name,string Revision);
internal sealed record PluginSecret(string Name,string Kind,string? Description);
internal sealed record PluginEnvironment(string Name,string? Description,string? DefaultValue,
    [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] bool Optional=false);
internal sealed record PluginSkill(string Path);
internal sealed record PluginManifest(string Id,string Name,string Version,string? Description,
    PluginSecret[]? RequiredSecrets,PluginEnvironment[]? RequiredEnv,PluginSkill[]? Skills,ManagedMcp[]? Mcps,JsonElement? Ui,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] bool DynamicConnections=false)
{
    internal static string ValidateId(string? id) =>
        id!=null && Regex.IsMatch(id,@"\A[a-z0-9][a-z0-9_-]{1,63}\z") && !WindowsFileNames.IsDeviceName(id) ? id : throw new WorkbenchError("插件 ID 无效");

    internal PluginManifest Validate()
    {
        ValidateId(Id);
        string name=WorkbenchInput.Text(Name,"插件名称",120);
        string version=WorkbenchInput.Text(Version,"插件版本",32);
        var secrets=RequiredSecrets??[];
        var env=RequiredEnv??[];
        var skills=Skills??[];
        var mcps=Mcps??[];
        if(Description?.Length>1024 || secrets.Length>32 || env.Length>32 || skills.Length>32 || mcps.Length>32)
            throw new WorkbenchError("插件清单超过字段或条目上限");
        var aliases=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach(var item in secrets)
            if(item==null || item.Kind is not ("text" or "file") || item.Description?.Length>512 ||
                !aliases.TryAdd(SecretReference.Name(item.Name),item.Kind))
                throw new WorkbenchError("插件所需密钥重复或无效");
        var variables=new HashSet<string>(StringComparer.Ordinal);
        foreach(var item in env)
            if(item==null || item.Description?.Length>512 || !PlainValue(item.DefaultValue??"") ||
                !variables.Add(SecretReference.Name(item.Name)))
                throw new WorkbenchError("插件所需环境项重复或无效");
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var validatedMcps=new List<ManagedMcp>();
        foreach(var mcp in mcps)
        {
            if(mcp==null || mcp.Transport!="stdio" || mcp.Id!=null || mcp.ProjectPath!=null ||
                mcp.Scope!="global" || mcp.Engines?.Length!=0 || !names.Add(mcp.Name))
                throw new WorkbenchError("插件只允许名称唯一的 stdio MCP");
            var validated=mcp.Validate(null);
            foreach(var value in validated.Args.Prepend(validated.Command!)) ValidateTemplate(value,false);
            foreach(var (key,value) in validated.Env)
            {
                if(key.StartsWith("FF_",StringComparison.OrdinalIgnoreCase)) throw new WorkbenchError("插件不能设置平台保留环境变量");
                ValidateTemplate(value!,true);
            }
            validatedMcps.Add(validated);
        }
        if(DynamicConnections && (Id!="ff-database-tools" || secrets.Length!=0 || env.Length!=0 ||
           validatedMcps is not [{Name:"database-tools",Command:"dotnet",Args:["${pluginDir}/DatabaseTools.dll"]} server] ||
           server.Env.Count!=1 || server.Env.GetValueOrDefault("DATABASE_TICKETS")!="${pluginDataDir}/tickets"))
            throw new WorkbenchError("动态连接只支持标准 DatabaseTools 服务，不能附加其他密钥和环境项");
        return this with {Name=name,Version=version,RequiredSecrets=secrets,RequiredEnv=env,Skills=skills,Mcps=validatedMcps.ToArray()};

        void ValidateTemplate(string value,bool environment)
        {
            if(SecretReference.IsReference(value))
            {
                var reference=SecretReference.Parse(value);
                if(!environment || !aliases.TryGetValue(reference.Alias,out string? kind) || kind!=reference.Kind)
                    throw new WorkbenchError("插件密钥引用必须在 MCP 环境中使用并声明正确类型");
                return;
            }
            if(value.StartsWith("${env:",StringComparison.Ordinal) && value.EndsWith('}') && variables.Contains(value[6..^1]))
                return;
            foreach(string root in new[]{"${pluginDir}","${pluginDataDir}"})
                if(value==root || value.StartsWith(root+"/",StringComparison.Ordinal))
                {
                    if(value!=root) PortablePath(value[(root.Length+1)..]);
                    return;
                }
            if(!PlainValue(value)) throw new WorkbenchError("插件清单含无效占位符或本机绝对路径");
        }
    }

    internal static bool LiteralValue(string value) => value.Length<=8192 && !value.Any(char.IsControl) &&
        !value.Contains("${",StringComparison.Ordinal);

    private static bool PlainValue(string value) => LiteralValue(value) && !Regex.IsMatch(value,@"(?:^|[=\s""'])(?:[A-Za-z]:|[/\\]|~[/\\])");

    internal static string PortablePath(string? value)
    {
        if(value==null || value.Length is 0 or >512 || value.Contains('\\')) throw new WorkbenchError("插件文件路径无效");
        var parts=value.Split('/');
        if(parts.Length>24 || parts.Any(p=>p.Length is 0 or >128 || p is "." or ".." ||
           p.Any(char.IsControl) || p.IndexOfAny([':', '<', '>', '"', '|', '?', '*'])>=0 ||
           p.EndsWith('.') || p.EndsWith(' ') || WindowsFileNames.IsDeviceName(p)))
            throw new WorkbenchError("插件文件路径不可移植");
        return value;
    }
}
