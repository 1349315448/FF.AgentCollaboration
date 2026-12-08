using System.Text;

namespace FF.AgentCollaboration.Domain;

internal sealed record InboxDelivery(IReadOnlyList<InboxItem> Items)
{
    internal const int Limit = 10;
    internal const int ByteLimit = 12 * 1024;

    internal InboxItem First => Items[0];
    internal string Id => First.Id;
    internal bool IsBatch => Items.Count > 1;
    internal bool LimitedByBytes { get; private init; }
    internal string Text => WithGuidance(null);
    internal string WithGuidance(string? guidance) => IsBatch
        ? $"【合并收件 · 共 {Items.Count} 条积压消息，请按顺序阅读并按每个 MSG_ID 的 REPLY_POLICY 分别处理。】\n" +
            string.Join('\n', Items.Select((item, index) => $"[{index + 1}/{Items.Count}] {item.AsText(index==0 ? guidance : null)}"))
        : First.AsText(guidance);
    internal string Pointer => IsBatch
        ? $"MSG_ID: {Id[..8]} | MSG_BATCH: {Items.Count} | Read via ff_collab receive_message batch=true messageId={Id[..8]}"
        : First.PtyPointer;

    internal static InboxDelivery Pack(IEnumerable<InboxItem> ordered)
    {
        var items = new List<InboxItem>();
        foreach (var item in ordered.Take(Limit))
        {
            items.Add(item);
            if (items.Count > 1 && Encoding.UTF8.GetByteCount(new InboxDelivery(items).Text) > ByteLimit)
            {
                items.RemoveAt(items.Count - 1);
                return new(items) { LimitedByBytes = true };
            }
        }
        return new(items);
    }
}
