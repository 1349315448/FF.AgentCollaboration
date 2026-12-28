using FF.AgentCollaboration.Domain;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class NotificationRepository(StoreSession db)
{
    // 阻断可证实的内部派单/过程消息冒充 task_completed 邮件提醒；同时独立核验 taskId 与十六进制 dedupeKey。
    internal void VerifyEmailTaskBinding(string topic, string kind, string? taskId, string? dedupeKey)
    {
        if (kind != "task_completed") return;
        if (taskId != null)
        {
            if (taskId.Length is not (8 or 32) || !taskId.All(Uri.IsHexDigit))
                throw new WorkbenchError("[EMAIL_TASK_BINDING_INVALID] taskId：请提供有效的 8 位或 32 位 MSG_ID。修复：传入用户原任务的 MSG_ID 或省略 taskId；邮件未发送。");
            var sources = LookupInboxSources(topic, taskId);
            if (sources.Count == 0)
                throw new WorkbenchError("[EMAIL_TASK_BINDING_INVALID] taskId：当前小组找不到该任务编号。修复：核对用户原任务的 MSG_ID；邮件未发送。", WorkbenchFailure.NotFound);
            if (sources.Any(IsInternalSource))
                throw InternalProgressBlocked("taskId");
        }
        if (dedupeKey is { Length: 8 or 32 } && dedupeKey.All(Uri.IsHexDigit) && LookupInboxSources(topic, dedupeKey).Any(IsInternalSource))
            throw InternalProgressBlocked("dedupeKey");
    }

    private List<string> LookupInboxSources(string topic, string reference) =>
        db.Read("SELECT source FROM inbox WHERE topic_id=$p0 AND id GLOB $p1 LIMIT 2",
            r => Optional(r, 0) ?? "", topic, reference.ToLowerInvariant() + (reference.Length == 8 ? "*" : ""));

    private static bool IsInternalSource(string source) =>
        source is not (InboxItem.ChatUser or InboxItem.PaneUser or InboxItem.ScheduleSource);

    private static WorkbenchError InternalProgressBlocked(string field) =>
        new($"[EMAIL_INTERNAL_PROGRESS_BLOCKED] {field}：内部 Agent 派单或过程消息不能冒充 task_completed 邮件通知。修复：仅在用户委托的整项结果完成时发送；邮件未发送。", WorkbenchFailure.Forbidden);

    internal bool ClaimEmailWindow(string topic, string kind, string? dedupe)
    {
        db.Exec("DELETE FROM email_windows WHERE sent_at<=unixepoch()-60");
        return db.Exec("""
            INSERT OR IGNORE INTO email_windows(topic,kind,dedupe,sent_at)
            SELECT $p0,$p1,$p2,unixepoch()
            WHERE $p2 IS NULL OR NOT EXISTS(SELECT 1 FROM email_windows WHERE topic=$p0 AND dedupe=$p2)
            """,topic,kind,dedupe) != 0;
    }

    internal void ReleaseEmailWindow(string topic, string kind) =>
        db.Exec("DELETE FROM email_windows WHERE topic=$p0 AND kind=$p1",topic,kind);
}
