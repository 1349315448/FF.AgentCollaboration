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
        return Mcp.Serve(Tools, (name, input) =>
        {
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
            else if (name is not (CollaborationTools.Send or CollaborationTools.ReportTask or CollaborationTools.Receive or CollaborationTools.RequestUserConfirmation or CollaborationTools.NotifyUserEmail))
                throw new WorkbenchError("请用 collab_call 执行此协作命令");
            AgentOperations.Validate(Definition(name)["inputSchema"]!,input);
            if (name == CollaborationTools.Receive)
            {
                using var store = new WorkbenchStore(root);
                var item = Receive(store,grant,input);
                receipt = item?.Id;
                return JsonSerializer.Serialize(Message(item));
            }
            if (name is CollaborationTools.FinishTopic or CollaborationTools.NotifyUserEmail ||
                name == CollaborationTools.RequestUserConfirmation && port is > 0)
                return CallHost(port,grant,name,input);
            return AgentOperations.Call(root,grant,name,input,port);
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
                + "收到推送时按通知领取，无需轮询。组长和组员职责见 read-team-skill。";
        },
            channelEnabled: () => channel, channel: ct => NotifyInbox(root,grant,ct), responseWritten: written =>
        {
            if (receipt == null) return;
            using var store = new WorkbenchStore(root);
            store.FinishNativeMessage(receipt,written);
            receipt = null;
        });
    }

    private static JsonObject Definition(string name) =>
        AgentOperations.Commands.TryGetValue(name,out var definition) ? definition : throw new WorkbenchError("未知协作命令");

    internal static InboxItem? Receive(WorkbenchStore store,string grant,JsonNode input)
    {
        string? id=(string?)input["messageId"];
        return store.TakeNativeMessage(grant,id,
            id is {Length:32} && (string?)input["channelReceipt"]==ChannelReceipt(grant,id));
    }

    internal static object? Message(InboxItem? item) => item == null ? null : new
    {
        id=item.Id, message=item.AsText(), text=item.Text, from=item.From,
        replyPolicy=item.ReplyPolicy, document=item.Document!=null, attachments=item.Files.Length, manual=item.NativeOffer is "manual" or "deferred" or "priority"
    };

    private static string CallHost(int? port,string grant,string command,JsonNode input)
    {
        if (port is not >0) throw new WorkbenchError("当前窗口缺少工作台地址");
        using var request=new HttpRequestMessage(HttpMethod.Post,$"http://127.0.0.1:{port}/api/agent/commands/{command}");
        request.Headers.Add("X-FF-Window-Grant",grant);
        request.Content=JsonContent.Create(input);
        using var response=Host.Send(request);
        var body=response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (!response.IsSuccessStatusCode)
            throw new WorkbenchError((string?)JsonNode.Parse(body)?["error"] ?? "工作台拒绝协作命令");
        return body;
    }

    private static string Notice(string id) =>
        $"收到工作台消息。使用 ff_collab receive_message 领取，或运行 FF.AgentCollaboration agent receive-message --messageId {id}";

    internal static string ChannelReceipt(string grant,string id) => Convert.ToHexString(
        System.Security.Cryptography.HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(grant),System.Text.Encoding.UTF8.GetBytes(id)))[..24];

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
            string? id;
            try { id = state.NextNativeOffer(grant); }
            catch (WorkbenchError e) when (e.Failure == WorkbenchFailure.Forbidden) { return; }
            if (id != null && id != notified)
            {
                Console.WriteLine(JsonSerializer.Serialize(new {jsonrpc="2.0", method="notifications/claude/channel",
                    @params=new {content=Notice(id) + " --channelReceipt " + ChannelReceipt(grant,id),meta=new {message_id=id}}}));
                Console.Out.Flush();
            }
            notified = id;
        } while (await timer.WaitForNextTickAsync(ct));
    }

}
