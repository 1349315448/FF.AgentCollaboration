using System.Threading.Channels;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FF.AgentCollaboration.Application;

internal sealed record OfflineNotice(string? Kind,string? Title,string? Summary,string? DedupeKey=null,string? TaskId=null);
internal sealed record NotificationDelivery(bool Sent,string? Reason=null);
internal delegate Task<NotificationDelivery> NotificationSender(string title,string summary,CancellationToken ct);

internal interface INotificationChannel
{
    // 配置快照隔离一次投递，统一冷却和脱敏发生在真正发送之前。
    NotificationSender? Prepare();
}

internal sealed class NotificationService(WorkbenchStartup startup,WorkbenchEvents events,INotificationChannel channel,
    ILogger<NotificationService> logger) : BackgroundService
{
    private readonly Channel<(string Topic,OfflineNotice Notice)> cards=Channel.CreateBounded<(string,OfflineNotice)>(32);

    internal void QueueConfirmation(string topic, string id, string title) =>
        cards.Writer.TryWrite((topic,new("confirmation_card","工作台有待确认事项",title,id)));

    internal bool QueueBlocked(string topic,string id,string summary,string title="工作台 Agent 异常停工") =>
        cards.Writer.TryWrite((topic,new("blocked",title,summary,id)));

    internal async Task<NotificationDelivery> Notify(string topic, OfflineNotice notice, CancellationToken ct)
    {
        if (notice.Kind is not ("decision_needed" or "confirmation_card" or "task_completed" or "blocked"))
            throw new WorkbenchError("邮件通知类型无效");
        string title = WorkbenchInput.Text(notice.Title,"邮件主题",120).ReplaceLineEndings(" ");
        string summary = WorkbenchInput.Text(notice.Summary,"邮件摘要",1000);
        CompliancePolicy.RequireNoPlaintextSecret(title,"title","邮件未发送");
        CompliancePolicy.RequireNoPlaintextSecret(summary,"summary","邮件未发送");
        string? dedupeKey = notice.DedupeKey == null ? null : WorkbenchInput.Text(notice.DedupeKey,"通知去重键",120);
        string? taskId = notice.TaskId == null ? null : WorkbenchInput.Text(notice.TaskId,"taskId",32);
        CompliancePolicy.RequireNoPlaintextSecret(dedupeKey,"dedupeKey","邮件未发送");
        CompliancePolicy.RequireNoPlaintextSecret(taskId,"taskId","邮件未发送");
        using (var checkDb = new WorkbenchStore(startup.Root))
            checkDb.VerifyEmailTaskBinding(topic,notice.Kind,taskId,dedupeKey);
        var send=channel.Prepare();
        if (send==null) return new(false,"not_configured");
        if (events.HasUnlockedPage) return new(false,"ui_active");
        using var db = new WorkbenchStore(startup.Root);
        if (!db.ClaimEmailWindow(topic,notice.Kind,dedupeKey)) return new(false,"cooldown");
        if (events.HasUnlockedPage)
        {
            db.ReleaseEmailWindow(topic,notice.Kind);
            return new(false,"ui_active");
        }
        return await send(ConfirmationExecution.Redact(title),ConfirmationExecution.Redact(summary),ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var card in cards.Reader.ReadAllAsync(stoppingToken))
        {
            try { await Notify(card.Topic,card.Notice,stoppingToken); }
            catch (Exception error) when (error is Microsoft.Data.Sqlite.SqliteException or WorkbenchError or IOException)
            { logger.LogWarning("Unable to prepare confirmation email: {ErrorType}",error.GetType().Name); }
        }
    }
}
