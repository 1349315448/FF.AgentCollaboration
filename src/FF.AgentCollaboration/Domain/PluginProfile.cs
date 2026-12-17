using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace FF.AgentCollaboration.Domain;

internal sealed record PluginProfile(string Alias,Dictionary<string,JsonElement> Values,string[] AllowedWindows);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ProfileField(string Name,string Label,string Type,bool Required=false,string[]? Options=null,
    string? SecretKind=null,bool Public=false,string? Hint=null)
{
    internal string Variable => "FF_PROFILE_FIELD_"+Name.ToUpperInvariant();
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ProfileToolRule(string Tool,bool Single=false,string? FileArgument=null,string? Directory=null,string? Extension=null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record PluginProfileSchema(string Label,string Argument,string ListTool,ProfileField[] Fields,
    ProfileToolRule[]? Tools=null)
{
    internal bool UsesVault => Fields.Any(f=>f.Type=="secret");

    internal void Validate(List<ManagedMcp> servers,PluginSecret[] secrets)
    {
        // 变量名由宿主生成，静态环境不能覆盖系统变量或引入另一套密钥。
        if(servers is not [var server] || secrets.Length!=0 ||
            server.Env.Keys.Any(k=>!Regex.IsMatch(k,@"\APLUGIN_[A-Z0-9_]{1,56}\z")))
            throw new WorkbenchError("多套配置仅支持单个 stdio 服务，静态环境仅允许 PLUGIN_ 前缀，密钥请在配置字段中声明");
        if(!Title(Label) || !Identifier(Argument) || !ToolName(ListTool) || Fields is not {Length:>=1 and <=16})
            throw new WorkbenchError("请声明配置标题、选择参数、列表工具和 1–16 个字段");
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase) {"alias","configured"};
        foreach(var f in Fields)
        {
            if(f==null || !Identifier(f.Name) || !names.Add(f.Name) || !Title(f.Label) ||
                f.Hint is {Length:>512} || f.Type is not ("text" or "select" or "secret" or "boolean"))
                throw new WorkbenchError("配置字段重复、保留或格式无效");
            if(f.Type=="select")
            {
                if(f.Options is not {Length:>=1 and <=32} options || options.Any(x=>!Value(x)) ||
                    options.Distinct().Count()!=options.Length)
                    throw new WorkbenchError("枚举字段需要 1–32 个不重复的有效选项");
            }
            else if(f.Public || f.Options!=null) throw new WorkbenchError("仅枚举字段可声明选项和公开显示");
            if(f.Type=="secret" ? f.SecretKind is not ("text" or "file") : f.SecretKind!=null)
                throw new WorkbenchError("密钥字段须声明 text 或 file 类型");
        }
        var tools=new HashSet<string>(StringComparer.OrdinalIgnoreCase){ListTool};
        if(Tools is {Length:>64}) throw new WorkbenchError("配置工具规则过多");
        foreach(var rule in Tools??[])
        {
            if(rule==null || !ToolName(rule.Tool) || !tools.Add(rule.Tool) ||
               rule.FileArgument!=null && !Identifier(rule.FileArgument) ||
               rule.FileArgument==null && (rule.Directory!=null || rule.Extension!=null) ||
               rule.Extension!=null && !Regex.IsMatch(rule.Extension,@"\A\.[a-zA-Z0-9]{1,16}\z"))
                throw new WorkbenchError("工具规则或项目文件预览声明无效");
            if(rule.Directory!=null) PluginManifest.PortablePath(rule.Directory);
        }
    }

    internal static bool Value(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length<=1024 &&
        PluginManifest.LiteralValue(value);
    private static bool Title(string? value) => value is {Length:<=64} && Value(value);
    private static bool Identifier(string? name) => name!=null && Regex.IsMatch(name,@"\A[A-Za-z][A-Za-z0-9_]{0,31}\z") &&
        name is not ("constructor" or "prototype");
    private static bool ToolName(string? name) => name!=null && Regex.IsMatch(name,@"\A[A-Za-z0-9_.-]{1,64}\z");
}
