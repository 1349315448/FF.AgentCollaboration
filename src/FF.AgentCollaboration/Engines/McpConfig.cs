using System.Text;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Engines;

// Each CLI keeps its existing launch-scoped collaboration server and native approval defaults.
internal static class McpConfig
{
    internal static bool Supports(string engine,string transport) => transport switch {
        "stdio" or "http" => EngineNames.Supports(engine) && engine != "antigravity",
        "sse" => EngineNames.Supports(engine) && engine is not ("codex" or "traecli" or "antigravity" or "dsh"),
        _ => false
    };

    internal static Dictionary<string,object> Servers(this EngineMcp mcp,string engine,object bridge)
    {
        var servers=new Dictionary<string,object>{{"ff_collab",bridge}};
        foreach (var m in mcp.Managed)
        {
            var config=new Dictionary<string,object?>();
            if (m.Transport=="stdio")
            {
                config["command"]=m.Command;
                config["args"]=m.Args;
                config["env"]=StdioEnvironment(m);
                if (engine!="qwen") config["type"]=engine=="copilot"?"local":"stdio";
            }
            else
            {
                config[engine=="qwen" && m.Transport=="http"?"httpUrl":"url"]=m.Url;
                config["headers"]=m.Headers;
                if(engine!="qwen") config["type"]=m.Transport;
            }
            if(engine=="copilot") config["tools"]=new[]{"*"};
            if(engine=="zcode") config["enabled"]=true;
            servers.Add(m.Name,config);
        }
        return servers;
    }

    // 只为工作台内置桥逐工具授权。通用写入、完整发信和托管 MCP 不继承这些例外。
    private static readonly string[] WorkbenchApprovals =
    [
        CollaborationTools.Help, CollaborationTools.Read, CollaborationTools.Receive,
        CollaborationTools.ReportTask, CollaborationTools.SendLocal, CollaborationTools.RequestUserConfirmation,
        CollaborationTools.ListPluginTools, CollaborationTools.CallPluginTool, CollaborationTools.ActionPlan
    ];

    internal static void AppendCodex(List<string> args,EngineMcp mcp)
    {
        static string Map(Dictionary<string,string?> values) => "{"+string.Join(", ",values.Select(p=>Quote(p.Key)+" = "+Quote(p.Value!)))+"}";
        if (mcp.Verb != "workbench-mcp") throw new WorkbenchError("工作台协作工具只允许使用内置桥");
        string approvals=string.Join(", ",WorkbenchApprovals.Select(tool=>tool+" = { approval_mode = \"approve\" }"));
        string launch="command = "+Quote(mcp.Command)+", args = ["+string.Join(", ",mcp.Arguments.Select(Quote))+
            "], env_vars = [\"FF_P0_WINDOW_GRANT\"], default_tools_approval_mode = \"prompt\", tools = { "+approvals+" }";
        args.AddRange(["-c","mcp_servers.ff_collab={"+launch+"}"]);
        foreach(var m in mcp.Managed)
        {
            string settings=m.Transport=="stdio"
                ? "command = "+Quote(m.Command!)+", args = ["+string.Join(", ",m.Args.Select(Quote))+"], env = "+Map(StdioEnvironment(m))
                : "url = "+Quote(m.Url!)+", http_headers = "+Map(m.Headers);
            args.AddRange(["-c","mcp_servers."+m.Name+"={"+settings+"}"]);
        }
    }

    internal static object[] AcpServers(EngineMcp mcp,string project)
    {
        static object[] Fields(Dictionary<string,string?> values) =>
            values.Select(field=>(object)new {name=field.Key,value=field.Value!}).ToArray();
        var managed = mcp.Managed.Select<ManagedMcp,object>(m =>
        {
            if (m.Transport is "http" or "sse")
                return new {type=m.Transport,name=m.Name,url=m.Url,headers=Fields(m.Headers)};
            string command=m.Command!;
            if (!Path.IsPathFullyQualified(command))
            {
                if (command.Contains('/') || command.Contains('\\')) command=Path.GetFullPath(command,project);
                else command=(OperatingSystem.IsWindows()
                    ? Infrastructure.Windows.WindowsCommand.Dependency(command,command+".exe",command+".cmd")
                    : Infrastructure.Processes.HostCommand.OnUnixPath(command))
                    ?? throw new WorkbenchError($"找不到托管 MCP「{m.Name}」的命令，请检查 PATH 或使用绝对路径");
            }
            return new {name=m.Name,command,args=m.Args,env=Fields(StdioEnvironment(m))};
        });
        var bridge = new {name="ff_collab",command=mcp.Command,args=mcp.Arguments,env=Array.Empty<object>()};
        return [bridge,..managed];
    }

    private static Dictionary<string,string?> StdioEnvironment(ManagedMcp m) => new(m.Env,StringComparer.OrdinalIgnoreCase)
    {
        ["FF_P0_WINDOW_GRANT"] = ""
    };

    private static string Quote(string value)
    {
        var result=new StringBuilder("\"");
        foreach(char c in value)
            result.Append(c switch { '"' => "\\\"", '\\' => "\\\\", _ when char.IsControl(c) => "\\u"+((int)c).ToString("x4"), _=>c.ToString() });
        return result.Append('"').ToString();
    }
}
