using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Application;

internal sealed record AgentReply(string Body, string? Hint = null);

internal static class DeliveryInbox
{
    internal const string HintHeader = "X-FF-Pending-Inbox";

    internal static bool IsTextCommand(string command) => command is CollaborationTools.ReadSkill or CollaborationTools.ReadKnowledgeSkill
        or CollaborationTools.ReadTeamSkill or CollaborationTools.ReadDevelopmentSkill or CollaborationTools.ReadProjectSkill or CollaborationTools.ReadDocument;

    internal static AgentReply Describe(WorkbenchStore state,string window,string body,bool plainText=false)
    {
        UnreadDelivery? pending;
        try { pending=state.UnreadDeliveries(window); }
        catch (Microsoft.Data.Sqlite.SqliteException error)
        {
            System.Diagnostics.Trace.TraceWarning("Inbox hint unavailable for {0}: SQLite {1}",window,error.SqliteErrorCode);
            return new(body);
        }
        if (pending==null) return new(body);

        string next=pending.ClaimableId is { } id
            ? $"可用 receive_message 领取下一条 {id[..8]}。"+
                (pending.Count>=2?"可传 batch=true 一次领取连续可合并的消息。":"")
            : "暂无可领取的正文，请查看工作台投递状态。";
        string hint=$"还有 {pending.Count} 条待处理收件，最早 {pending.OldestId[..8]} 来自 {pending.OldestSender}。{next}";
        if (!plainText && body.AsSpan().TrimStart().StartsWith("{",StringComparison.Ordinal) && JsonNode.Parse(body) is JsonObject json)
        {
            json["pendingInbox"]=JsonSerializer.SerializeToNode(new
            {
                count=pending.Count, oldestId=pending.OldestId[..8], oldestSender=pending.OldestSender,
                claimableId=pending.ClaimableId?[..8], hint
            });
            return new(json.ToJsonString());
        }
        return new(body,hint);
    }

    internal static string EncodeHint(string hint) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(hint));
    internal static string DecodeHint(string hint) => System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(hint));

    internal static string Receipt(string grant,string id) => Convert.ToHexString(
        System.Security.Cryptography.HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(grant),System.Text.Encoding.UTF8.GetBytes(id)))[..24];

    internal static (string? Id,string Body) Receive(WorkbenchStore state,string grant,AgentWindow caller,JsonNode input,bool activePull)
    {
        string? id=(string?)input["messageId"];
        var delivery=state.TakeNativeMessage(grant,id,id is {Length:32} && (string?)input["channelReceipt"]==Receipt(grant,id),
            activePull,(bool?)input["batch"]==true);
        if (delivery==null) return (null,"null");
        string? guidance=TaskGuidance.ForReceipt(state,grant,caller,delivery);
        return (delivery.Id,Message(delivery,guidance));
    }

    private static object Item(InboxItem item,string? guidance=null) => new
    {
        id=item.Id, message=item.AsText(guidance), text=item.Text, from=item.From,
        replyPolicy=item.ReplyPolicy, document=item.Document!=null, attachments=item.Files.Length,
        manual=item.NativeOffer is "manual" or "deferred" or "priority" or "batch-manual",
        interruptRetry=item.Source==InboxItem.InterruptRetrySource
    };

    private static string Message(InboxDelivery delivery,string? guidance)
    {
        if (!delivery.IsBatch) return JsonSerializer.Serialize(Item(delivery.First,guidance));
        string message=delivery.WithGuidance(guidance);
        if (Encoding.UTF8.GetByteCount(message)>InboxDelivery.ByteLimit) message=delivery.Text;
        return JsonSerializer.Serialize(new
        {
            id=delivery.Id, message,
            text=string.Join('\n',delivery.Items.Select(item=>item.Text)), from="合并收件",
            document=delivery.Items.Any(item=>item.Document!=null), attachments=delivery.Items.Sum(item=>item.Files.Length),
            manual=delivery.First.NativeOffer is "manual" or "batch-manual", items=delivery.Items.Select(item=>Item(item))
        });
    }
}
