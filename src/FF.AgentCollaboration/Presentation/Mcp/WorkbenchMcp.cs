using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FF.AgentCollaboration.Application;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Presentation.McpServer;

internal static class WorkbenchMcp
{
    private static readonly HttpClient Host = new(new SocketsHttpHandler { UseProxy=false, AllowAutoRedirect=false });
    private static readonly string[] ReadCommands =
    [
        CollaborationTools.ListWindows, CollaborationTools.KnowledgeTeam, CollaborationTools.KnowledgeSearch,
        CollaborationTools.KnowledgeRead, CollaborationTools.ReadSkill, CollaborationTools.ReadProjectSkill,
        CollaborationTools.ReadTeamSkill, CollaborationTools.ReadDevelopmentSkill, CollaborationTools.ReadKnowledgeSkill
    ];
    private static readonly JsonObject ReadTool = JsonSerializer.SerializeToNode(new
    {
        name=CollaborationTools.Read,
        description="Read skills, authorized knowledge or the current roster. Use collab_help for command arguments. Does not accept writes or allTopics=true.",
        inputSchema=new { type="object", properties=new { command=new {type="string", @enum=ReadCommands},
            args=new {type="object", additionalProperties=true} }, required=new[] {"command"}, additionalProperties=false }
    })!.AsObject();
    private static readonly JsonObject HelpTool = JsonSerializer.SerializeToNode(new
    {
        name=CollaborationTools.Help, description="List collaboration commands or look up a single command schema.",
        inputSchema=new { type="object", properties=new { command=new {type="string"} }, additionalProperties=false }
    })!.AsObject();
    private static readonly object[] Tools =
    [
        AgentCommands.All[CollaborationTools.SendLocal],
        AgentCommands.All[CollaborationTools.Send],
        AgentCommands.All[CollaborationTools.RequestUserConfirmation],
        AgentCommands.All[CollaborationTools.NotifyUserEmail],
        AgentCommands.All[CollaborationTools.ReportTask],
        AgentCommands.All[CollaborationTools.Receive],
        AgentCommands.All[CollaborationTools.ListSecrets],
        AgentCommands.All[CollaborationTools.ListSchedules],
        AgentCommands.All[CollaborationTools.ListPlugins],
        AgentCommands.All[CollaborationTools.ListPluginTools],
        AgentCommands.All[CollaborationTools.CallPluginTool],
        AgentCommands.All[CollaborationTools.ActionPlan],
        ReadTool, HelpTool,
        new { name=CollaborationTools.Call, description="Run other workbench commands as this window. Prefer collab_read for knowledge, skills and the local roster.",
            inputSchema=new { type="object", properties=new { command=new {type="string"}, args=new {type="object"} },
                required=new[] {"command"}, additionalProperties=false } }
    ];

    internal static Task Serve(string root, int? port)
    {
        string grant = Mcp.WindowGrant();
        string? receipt = null;
        string? inboxHint = null;
        return Mcp.Serve(Tools, (name, input) =>
        {
            inboxHint=null;
            if (name == CollaborationTools.Help)
            {
                using var state = new WorkbenchStore(root);
                AgentOperations.Caller(state,grant);
                AgentCommandInput.Validate(HelpTool["inputSchema"]!,input);
                return ((string?)input["command"])?.Replace('-', '_') switch
                {
                    null => JsonSerializer.Serialize(AgentCommands.All.Keys),
                    CollaborationTools.Read => ReadTool.ToJsonString(),
                    string command => Definition(command).ToJsonString()
                };
            }
            bool readOnly = name == CollaborationTools.Read;
            if (readOnly || name == CollaborationTools.Call)
            {
                // 新命令默认没有免提示权限。先校验枚举，再按目标命令的原始契约校验参数。
                if (readOnly) AgentCommandInput.Validate(ReadTool["inputSchema"]!,input);
                name = ((string?)input["command"] ?? "").Replace('-', '_');
                input = input["args"] ?? new JsonObject();
            }
            else if (name is not (CollaborationTools.SendLocal or CollaborationTools.Send or CollaborationTools.ReportTask or CollaborationTools.Receive or CollaborationTools.RequestUserConfirmation or CollaborationTools.NotifyUserEmail or CollaborationTools.ListSecrets or CollaborationTools.ListSchedules or CollaborationTools.ListPlugins
                or CollaborationTools.ListPluginTools or CollaborationTools.CallPluginTool or CollaborationTools.ActionPlan))
                throw new WorkbenchError("请用 collab_call 执行此协作命令");
            AgentCommandInput.Validate(Definition(name)["inputSchema"]!,input);
            if (readOnly && name == CollaborationTools.ListWindows && (bool?)input["allTopics"] == true)
                throw new WorkbenchError("只读协作入口仅支持当前小组");
            AgentReply reply;
            if (name == CollaborationTools.Receive)
            {
                using var store = new WorkbenchStore(root);
                var caller=AgentOperations.Caller(store,grant);
                var delivered=DeliveryInbox.Receive(store,grant,caller,input,activePull:true);
                receipt=delivered.Id;
                reply=DeliveryInbox.Describe(store,caller.Id,delivered.Body);
            }
            else if (name is CollaborationTools.KnowledgeCreate or CollaborationTools.FinishTopic or CollaborationTools.NotifyUserEmail or
                CollaborationTools.ActionPlan or CollaborationTools.ListPluginTools or CollaborationTools.CallPluginTool or CollaborationTools.RequestUserConfirmation)
                reply=CallHost(port,grant,name,input);
            else reply=AgentOperations.Call(root,grant,name,input,port);
            inboxHint=reply.Hint;
            return reply.Body;
        }, () =>
        {
            using var state=new WorkbenchStore(root);
            var caller=AgentOperations.Caller(state,grant);
            string identity = caller.Role == null ? "" : $"当前窗口身份：{caller.Role}。";
            if (state.DedicatedReader(caller.Id)) identity += "当前是专用审阅会话。按来信授权审阅并回信。";
            if (caller.DedicatedReadOnly && caller.Engine=="copilot") identity += "使用 ff_agent_command 执行本机 CLI；扩展启用与首次运行由用户在原生界面确认。";
            else if (caller.IsLeader) identity += "你是本话题组长。";
            return $"当前窗口 @{caller.Name}，所属话题「{state.Topic(caller.TopicId).Name}」。{identity} "
                + "收到通知先 receive_message。用 collab_help 查参数，collab_read 读技能、查知识及本组名单。"
                + "本组单人纯文字或回复本组用户用 send_local_message，附件、跨组和多人用 send_to_agent。插件用 list_plugin_tools、call_plugin_tool，多步用 action_plan；收到 awaiting_user 等原卡。其他操作用 collab_call。"
                + "仅 MCP 不可用时用 FF.AgentCollaboration agent --help。审批拒绝后停止，不改走 CLI。";
        },
        contextUpdate: () => inboxHint, responseWritten: written =>
        {
            if (receipt == null) return;
            using var store = new WorkbenchStore(root);
            store.FinishNativeMessage(receipt,written);
            receipt = null;
        });
    }

    private static JsonObject Definition(string name) =>
        AgentCommands.All.TryGetValue(name,out var definition) ? definition : throw new WorkbenchError("未知协作命令");

    private static AgentReply CallHost(int? port,string grant,string command,JsonNode input)
    {
        if (port is not >0) throw new WorkbenchError("当前窗口缺少工作台地址");
        using var request=new HttpRequestMessage(HttpMethod.Post,$"http://127.0.0.1:{port}/api/agent/commands/{command}");
        request.Headers.Add("X-FF-Window-Grant",grant);
        request.Content=JsonContent.Create(input);
        using var response=Host.Send(request);
        var body=response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (!response.IsSuccessStatusCode)
            throw new WorkbenchError((string?)JsonNode.Parse(body)?["error"] ?? "工作台拒绝协作命令");
        return new(body,response.Headers.TryGetValues(DeliveryInbox.HintHeader,out var hints)
            ? DeliveryInbox.DecodeHint(hints.Single()) : null);
    }
}
