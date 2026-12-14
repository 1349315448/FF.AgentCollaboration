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
    private static readonly object[] Tools =
    [
        AgentOperations.Commands[CollaborationTools.Send],
        AgentOperations.Commands[CollaborationTools.RequestUserConfirmation],
        AgentOperations.Commands[CollaborationTools.NotifyUserEmail],
        AgentOperations.Commands[CollaborationTools.ReportTask],
        AgentOperations.Commands[CollaborationTools.Receive],
        AgentOperations.Commands[CollaborationTools.ListSecrets],
        AgentOperations.Commands[CollaborationTools.ListSchedules],
        AgentOperations.Commands[CollaborationTools.ListPlugins],
        new { name="collab_call", description="Run a workbench command as this window. Use collab_help for its arguments.",
            inputSchema=new { type="object", properties=new { command=new {type="string"}, args=new {type="object"} },
                required=new[] {"command"}, additionalProperties=false } },
        new { name="collab_help", description="List collaboration commands or look up a single command schema.",
            inputSchema=new { type="object", properties=new { command=new {type="string"} }, additionalProperties=false } }
    ];

    internal static Task Serve(string root, int? port)
    {
        string grant = Mcp.WindowGrant();
        bool channel=false;
        string? receipt = null;
        string? inboxHint = null;
        return Mcp.Serve(Tools, (name, input) =>
        {
            inboxHint=null;
            if (name == "collab_help")
            {
                var command = (string?)input["command"];
                return command == null ? JsonSerializer.Serialize(AgentOperations.Commands.Keys)
                    : Definition(command.Replace('-', '_')).ToJsonString();
            }
            if (name == "collab_call")
            {
                name = ((string?)input["command"] ?? "").Replace('-', '_');
                input = input["args"] ?? new JsonObject();
            }
            else if (name is not (CollaborationTools.Send or CollaborationTools.ReportTask or CollaborationTools.Receive or CollaborationTools.RequestUserConfirmation or CollaborationTools.NotifyUserEmail or CollaborationTools.ListSecrets or CollaborationTools.ListSchedules or CollaborationTools.ListPlugins))
                throw new WorkbenchError("请用 collab_call 执行此协作命令");
            AgentOperations.Validate(Definition(name)["inputSchema"]!,input);
            AgentReply reply;
            if (name == CollaborationTools.Receive)
            {
                using var store = new WorkbenchStore(root);
                var caller=AgentOperations.Caller(store,grant);
                var delivered=DeliveryInbox.Receive(store,grant,caller,input,activePull:true);
                receipt=delivered.Id;
                reply=DeliveryInbox.Describe(store,caller.Id,delivered.Body);
            }
            else if (name is CollaborationTools.FinishTopic or CollaborationTools.NotifyUserEmail or
                CollaborationTools.ListPluginTools or CollaborationTools.CallPluginTool or CollaborationTools.RequestUserConfirmation ||
                (port!=null && Environment.GetEnvironmentVariable("FF_DESKTOP_NOTICES")=="1" && DesktopNotices.CompletesTask(name,input)))
                reply=CallHost(port,grant,name,input);
            else reply=AgentOperations.Call(root,grant,name,input,port);
            inboxHint=reply.Hint;
            return reply.Body;
        }, () =>
        {
            using var state=new WorkbenchStore(root);
            var caller=AgentOperations.Caller(state,grant);
            channel=!caller.PlatformInbox && caller.Engine=="claude";
            string identity = caller.Role == null ? "" : $"当前窗口身份：{caller.Role}。";
            if (state.DedicatedReader(caller.Id)) identity += "当前是专用审阅会话。按来信授权审阅并回信。";
            if (caller.DedicatedReadOnly && caller.Engine=="copilot") identity += "使用 ff_agent_command 执行本机 CLI；扩展启用与首次运行由用户在原生界面确认。";
            else if (caller.IsLeader) identity += "你是本话题组长。";
            return $"当前窗口 @{caller.Name}，所属话题「{state.Topic(caller.TopicId).Name}」。{identity} "
                + "协作优先使用 ff_collab 工具，其他操作用 collab_call，查参数用 collab_help。MCP 不可用时使用 FF.AgentCollaboration agent --help。"
                + "收到通知先领取；用 collab_call 按需读技能或查 kb_search。组长和组员职责见 read-team-skill。";
        },
        contextUpdate: () => inboxHint, channelEnabled: () => channel, channel: ct => NotifyInbox(root,grant,ct), responseWritten: written =>
        {
            if (receipt == null) return;
            using var store = new WorkbenchStore(root);
            store.FinishNativeMessage(receipt,written);
            receipt = null;
        });
    }

    private static JsonObject Definition(string name) =>
        AgentOperations.Commands.TryGetValue(name,out var definition) ? definition : throw new WorkbenchError("未知协作命令");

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

    private static string Notice(string id,bool batch) =>
        $"收到工作台消息。使用 ff_collab receive_message{(batch?" 传入 batch=true":"")} 领取，或运行 FF.AgentCollaboration agent receive-message --messageId {id}"+
        (batch?" --batch true":"");

    private static async Task NotifyInbox(string root, string grant, CancellationToken ct)
    {
        using var state = new WorkbenchStore(root);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        string? notified = null;
        long version = -1;
        do
        {
            var current = state.DataVersion;
            if (current == version) continue;
            version = current;
            var offer=(Id:(string?)null,Attempt:0,Batch:false);
            try { offer = state.NextChannelNotice(grant); }
            catch (WorkbenchError e) when (e.Failure == WorkbenchFailure.Forbidden) { return; }
            string? notification=offer.Id == null ? null : offer.Id+":"+offer.Attempt;
            if (offer.Id is { } id && notification != notified)
            {
                Console.WriteLine(JsonSerializer.Serialize(new {jsonrpc="2.0", method="notifications/claude/channel",
                    @params=new {content=Notice(id,offer.Batch) + " --channelReceipt " + DeliveryInbox.Receipt(grant,id),meta=new {message_id=id}}}));
                Console.Out.Flush();
            }
            notified = notification;
        } while (await timer.WaitForNextTickAsync(ct));
    }

}
