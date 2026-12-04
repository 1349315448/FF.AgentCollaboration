using System.Net;
using System.Net.Mail;
using System.Threading.Channels;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FF.AgentCollaboration.Application;

internal sealed record EmailPreset(string Id, string Label, string Host, int Port, string Security);
internal sealed record EmailConfiguration(bool Enabled, string Provider, string Host, int Port, string Security,
    string Address, string? Password);
internal sealed record EmailNotice(string? Kind, string? Title, string? Summary, string? DedupeKey = null);
internal sealed record EmailDelivery(bool Sent, string? Reason = null);

internal sealed class EmailNotifications(WorkbenchStartup startup, WorkbenchEvents events, IDataProtectionProvider protection,
    ILogger<EmailNotifications> logger) : BackgroundService
{
    private static readonly EmailPreset[] Presets =
    [
        new("qq", "QQ 邮箱", "smtp.qq.com", 465, "ssl"),
        new("163", "网易 163", "smtp.163.com", 465, "ssl"),
        new("126", "网易 126", "smtp.126.com", 465, "ssl"),
        new("exmail", "腾讯企业邮", "smtp.exmail.qq.com", 465, "ssl"),
        new("aliyun", "阿里邮箱", "smtp.aliyun.com", 465, "ssl"),
        new("aliyun-enterprise", "阿里企业邮", "smtp.qiye.aliyun.com", 465, "ssl"),
        new("gmail", "Gmail", "smtp.gmail.com", 465, "ssl"),
        new("outlook", "Outlook", "smtp.office365.com", 587, "starttls")
    ];

    private readonly ProtectedJsonSetting<EmailConfiguration> setting =
        new(protection,"FF.AgentCollaboration.Email.v1","email_notification_settings");
    private readonly Lock settingsLock = new();
    private readonly Channel<(string Topic, EmailNotice Notice)> cards = Channel.CreateBounded<(string,EmailNotice)>(32);

    internal object Settings()
    {
        var saved = Read();
        return new { presets = Presets, settings = saved is null ? null : saved with { Password = null },
            hasPassword = !string.IsNullOrEmpty(saved?.Password) };
    }

    internal object Save(EmailConfiguration input)
    {
        string provider = input.Provider ?? "custom";
        var preset = Presets.FirstOrDefault(item => item.Id == provider);
        if (preset == null && provider != "custom") throw new WorkbenchError("请选择邮箱类型");
        string host = preset?.Host ?? input.Host?.Trim() ?? "";
        int port = preset?.Port ?? input.Port;
        string security = preset?.Security ?? input.Security ?? "";
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown || port is < 1 or > 65535 ||
            security is not ("ssl" or "starttls" or "none") ||
            (security == "none" && (!IPAddress.TryParse(host, out var address) || !IPAddress.IsLoopback(address))))
            throw new WorkbenchError("请输入 SMTP 主机、端口和加密方式。仅环回 IP 可使用明文测试");
        string mailbox = (input.Address ?? "").Trim();
        if (mailbox.Length > 254 || mailbox.Any(ch => ch is <= ' ' or >= '\u007f') ||
            !MailAddress.TryCreate(mailbox, out var parsed) || parsed.Address != mailbox)
            throw new WorkbenchError("请输入单个邮箱地址");

        lock (settingsLock)
        {
            var previous = Read();
            string? password = input.Password;
            if (password == null && previous is not null && previous.Host == host && previous.Port == port &&
                previous.Security == security && previous.Address == mailbox) password = previous.Password;
            if (password is { Length: > 1024 } || (input.Enabled && security != "none" && string.IsNullOrEmpty(password)))
                throw new WorkbenchError("请输入有效的邮箱授权码");
            if (security == "none" && !string.IsNullOrEmpty(password))
                throw new WorkbenchError("环回明文测试不发送授权码");
            var saved = new EmailConfiguration(input.Enabled,provider,host,port,security,mailbox,password);
            using var db = new WorkbenchStore(startup.Root);
            setting.Save(db,saved);
        }
        return Settings();
    }

    private EmailConfiguration? Read()
    {
        using var db = new WorkbenchStore(startup.Root);
        var (saved,readError) = setting.Read(db);
        if (readError) logger.LogDebug("Could not read saved email settings");
        return saved;
    }

    internal Task<EmailDelivery> Test(CancellationToken ct)
    {
        var settings = Read() ?? throw new WorkbenchError("请先保存邮箱设置");
        if (settings.Security != "none" && string.IsNullOrEmpty(settings.Password))
            throw new WorkbenchError("请先保存邮箱授权码");
        return Send(settings,"FF 工作台测试邮件","工作台已成功连接邮箱。",ct);
    }

    internal void QueueConfirmation(string topic, string id, string title) =>
        cards.Writer.TryWrite((topic,new("confirmation_card","工作台有待确认事项",title,id)));

    internal async Task<EmailDelivery> Notify(string topic, EmailNotice notice, CancellationToken ct)
    {
        if (notice.Kind is not ("decision_needed" or "confirmation_card" or "task_completed" or "blocked"))
            throw new WorkbenchError("邮件通知类型无效");
        string title = WorkbenchInput.Text(notice.Title,"邮件主题",120).ReplaceLineEndings(" ");
        string summary = WorkbenchInput.Text(notice.Summary,"邮件摘要",1000);
        string? dedupeKey = notice.DedupeKey == null ? null : WorkbenchInput.Text(notice.DedupeKey,"通知去重键",120);
        var settings = Read();
        if (settings?.Enabled != true) return new(false,"not_configured");
        if (events.HasUnlockedPage) return new(false,"ui_active");
        using var db = new WorkbenchStore(startup.Root);
        if (!db.ClaimEmailWindow(topic,notice.Kind,dedupeKey)) return new(false,"cooldown");
        if (events.HasUnlockedPage)
        {
            db.ReleaseEmailWindow(topic,notice.Kind);
            return new(false,"ui_active");
        }
        return await Send(settings,ConfirmationExecution.Redact(title),ConfirmationExecution.Redact(summary),ct);
    }

    private async Task<EmailDelivery> Send(EmailConfiguration settings, string title, string summary, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            await SmtpMail.Send(settings,title,summary,deadline.Token);
            return new(true);
        }
        catch (Exception error) when (error is IOException or System.Net.Sockets.SocketException or
            System.Security.Authentication.AuthenticationException or OperationCanceledException)
        {
            logger.LogWarning("Email notification failed: {ErrorType}",error.GetType().Name);
            return new(false,"smtp_unavailable");
        }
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
