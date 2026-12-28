using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Application;

internal static class HandoffService
{
    private const string ReturnHint = "完成后用 ff_collab 的 send_to_agent 回送结论、改动文件清单和验证结果，MCP 不可用时运行 FF.AgentCollaboration agent send-to-agent。用 document 附上验收记录，replyTo 填原消息编号。";
    internal const string AllMembers = "@全部";

    // 只走本机单收件人路径，不能因地址未命中而改投联邦、关联小组或回程地址。
    internal static InboxItem SendLocal(WorkbenchStore state, string grant, string? address, string? text,
        string? replyTo, bool? finalReply, string? replyPolicy)
    {
        string target = WorkbenchInput.Text(address, "收件 Agent", 160);
        string message = Message(text, null, []);
        if (target == AllMembers || target.Contains('/'))
            throw new WorkbenchError("仅支持本组单个本机收件人");
        if (replyTo == null && (finalReply.HasValue || target == InboxItem.ChatUserAddress))
            throw new WorkbenchError("请用 replyTo 指定回信对应的 MSG_ID");
        if (target == InboxItem.ChatUserAddress)
            return state.PostToUserChat(grant,replyTo,message,[],null,finalReply ?? true,sameTopicOnly:true);
        return state.Send(grant,target,message,[],null,null,false,replyTo,finalReply ?? true,
            InboxItem.ValidateReplyPolicy(replyPolicy),sameTopicOnly:true);
    }

    internal static object Broadcast(WorkbenchStore state, string grant, string? text, string? document, string[] files,
        string? hint, string[] externalTargets, string? replyPolicy)
    {
        var local = state.PostAgentChat(grant,[],Message(text,document,files),files,document,NormalizeHint(hint),
            allMembers:true,external:externalTargets.Select(WorkbenchInput.Id).ToArray(),replyPolicy:replyPolicy);
        return DeliveryList(local);
    }

    internal static object SendGroup(WorkbenchStore state, string grant, string[] targets, string? text, string? document,
        string[] files, string? hint, bool supersede, string? replyPolicy) => DeliveryList(state.PostAgentChat(grant, targets.Select(target =>
            WorkbenchInput.Text(target,"收件 Agent",160)).ToArray(),Message(text,document,files),files,document,NormalizeHint(hint),
            allMembers:false,external:[],supersede:supersede,replyPolicy:replyPolicy));

    private static object DeliveryList(InboxItem[] items) =>
        new { deliveries = items.Select(item => new { item.Id, item.Target, status = "queued" }).ToArray() };

    internal static InboxItem Send(WorkbenchStore state, string grant, string? targetValue, string? messageValue,
        string? documentValue, string? resendValue, string[] files, string? hint, bool supersedePrevious, string? replyTo=null, bool? finalReply=null, string? replyPolicy=null)
    {
        if (resendValue != null)
        {
            if (messageValue != null || documentValue != null || replyTo != null || finalReply != null || replyPolicy != null)
                throw new WorkbenchError("重发时请省略 message 和 document");
            string? address = targetValue == null ? null : WorkbenchInput.Text(targetValue, "收件 Agent", 160);
            string id=WorkbenchInput.Id(resendValue);
            return state.ResendPeer(grant,id,address,supersedePrevious) ?? state.Resend(grant, id, address, supersedePrevious);
        }
        string target = WorkbenchInput.Text(targetValue, "收件 Agent", 160);
        string message = Message(messageValue, documentValue, files);
        hint = NormalizeHint(hint);
        if (finalReply.HasValue && replyTo==null) throw new WorkbenchError("请用 replyTo 指定回信对应的 MSG_ID");
        if (replyTo!=null && hint!=null) throw new WorkbenchError("关联回信不能同时要求对方再次回信");
        if (target == InboxItem.ChatUserAddress)
        {
            if (hint != null || (replyTo == null && files.Length == 0 && documentValue == null && !HasDeliveryLink(message)))
                throw new WorkbenchError("回复工作台用户时请关联 MSG_ID；主动交付时请附上文件或网址");
            return state.PostToUserChat(grant,replyTo,message,files,documentValue,finalReply ?? true);
        }
        return state.SendGroupCollaboration(grant,target,message,files,documentValue,hint,supersedePrevious,replyTo,finalReply,replyPolicy)
            ?? state.SendFederated(grant,target,message,files,documentValue,hint,supersedePrevious,replyTo,finalReply,replyPolicy)
            ?? state.Send(grant, target, message, files, hint, documentValue, supersedePrevious,replyTo,finalReply??true,replyPolicy);
    }

    private static bool HasDeliveryLink(string message) =>
        System.Text.RegularExpressions.Regex.Matches(message, """https?://[^\s<>"«»“”，。！？；、]+""",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)
            .Any(m => Uri.TryCreate(m.Value, UriKind.Absolute, out var uri) && uri.Host.Length > 0 && uri.UserInfo.Length == 0);

    private static string Message(string? text, string? document, string[] files)
    {
        if (files.Length > 20) throw new WorkbenchError("一次最多附带 20 个文件");
        return WorkbenchInput.Text(text, document == null ? "消息" : "文档摘要", document == null ? 120_000 : 500);
    }

    private static string? NormalizeHint(string? hint)
    {
        hint = hint?.Trim();
        if (string.IsNullOrEmpty(hint) || hint.Equals("false", StringComparison.OrdinalIgnoreCase)) return null;
        return hint.Equals("true", StringComparison.OrdinalIgnoreCase) ? ReturnHint : WorkbenchInput.Text(hint, "回送提示", 1_000);
    }
}
