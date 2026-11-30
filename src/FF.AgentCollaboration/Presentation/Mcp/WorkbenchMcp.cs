using System.Text.Json;
using FF.AgentCollaboration.Application;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Presentation.McpServer;

internal static class WorkbenchMcp
{
    internal static Task Serve(string root, int? port)
    {
        string grant = Mcp.WindowGrant();
        bool channel=false;
        string? receipt = null;
        return Mcp.Serve([], (name, input) =>
        {
            if (!channel || name != CollaborationTools.Receive)
                throw new WorkbenchError("主动操作请使用 FF.AgentCollaboration agent --help");
            using var store = new WorkbenchStore(root);
            string? id = (string?)input["messageId"];
            var item = store.TakeNativeMessage(grant, id == null ? null : WorkbenchInput.Id(id),
                id != null && (string?)input["channelReceipt"] == ChannelReceipt(grant,id));
            receipt = item?.Id;
            return item == null ? "null" : JsonSerializer.Serialize(new {id=item.Id, message=item.AsText()});
        }, () =>
        {
            using var state=new WorkbenchStore(root);
            var caller=AgentOperations.Caller(state,grant);
            channel=caller.Engine is "claude" or "codebuddy";
            string identity = caller.Role == null ? "" : $"当前窗口身份：{caller.Role}。";
            if (state.DedicatedReader(caller.Id)) identity += "当前是专用审阅会话。按来信授权审阅并回信。";
            if (caller.DedicatedReadOnly && caller.Engine=="copilot") identity += "使用 ff_agent_command 执行本机 CLI；扩展启用与首次运行由用户在原生界面确认。";
            else if (caller.IsLeader) identity += "你是本话题组长。";
            return $"当前窗口 @{caller.Name}，所属话题「{state.Topic(caller.TopicId).Name}」。{identity} "
                + "平台操作使用 FF.AgentCollaboration agent --help；先读 FF.AgentCollaboration agent read-collaboration-skill。"
                + "收到推送时按通知领取，无需轮询。组长和组员职责见 read-team-skill。";
        },
            channelEnabled: () => channel, channel: ct => NotifyInbox(root,grant,ct), responseWritten: written =>
        {
            if (receipt == null) return;
            using var store = new WorkbenchStore(root);
            store.FinishNativeMessage(receipt,written);
            receipt = null;
        },listTools:()=>channel ? [AgentOperations.Commands[CollaborationTools.Receive]] : []);
    }

    private static string Notice(string id) => $"收到工作台消息。运行 FF.AgentCollaboration agent receive-message --messageId {id}";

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
