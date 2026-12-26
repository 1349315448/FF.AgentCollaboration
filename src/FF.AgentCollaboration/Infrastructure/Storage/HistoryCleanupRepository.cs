using System.Globalization;
using FF.AgentCollaboration.Domain;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class HistoryCleanupRepository(StoreSession db)
{
    internal int LogCount() => db.Read("SELECT (SELECT count(*) FROM inbox)+(SELECT count(*) FROM chat_post)", row => row.GetInt32(0)).Single();

    internal object CleanLogs(int? days)
    {
        if (days is not (0 or 7 or 15 or 30)) throw new WorkbenchError("请选择全部、7、15 或 30 天前的日志");
        const string expired = "state<>'writing' AND ($p0 IS NULL OR created_at IS NULL OR julianday(created_at)<julianday($p0))";
        string? cutoff = days == 0 ? null : DateTime.UtcNow.AddDays(-days.Value).ToString("O", CultureInfo.InvariantCulture);
        int deleted = 0;
        deleted = db.Exec("DELETE FROM inbox WHERE " + expired, cutoff);
        deleted += db.Exec("""
            DELETE FROM chat_post WHERE ($p0 IS NULL OR julianday(created_at)<julianday($p0))
            AND NOT EXISTS(SELECT 1 FROM chat_delivery d JOIN inbox i ON d.id=i.id WHERE d.post=chat_post.id AND i.state='writing')
            """, cutoff);
        db.Exec("DELETE FROM chat_delivery WHERE NOT EXISTS(SELECT 1 FROM chat_post p WHERE p.id=chat_delivery.post)");
        new ChatTraceRepository(db).CleanChatTraces();
        // 保留旧客户端的响应字段。文件改由独立的缓存清理入口回收。
        return new { deleted, files = 0, retained = 0, total = LogCount() };
    }
}
