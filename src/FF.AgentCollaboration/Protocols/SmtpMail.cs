using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Globalization;

namespace FF.AgentCollaboration.Protocols;

internal sealed record SmtpConnection(string Host,int Port,string Security,string Address,string? Password);

internal static class SmtpMail
{
    internal static async Task Send(SmtpConnection settings, string title, string summary, CancellationToken ct)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(settings.Host, settings.Port, ct);
        using NetworkStream network = client.GetStream();
        using SslStream? tls = settings.Security == "none" ? null : new SslStream(network, leaveInnerStreamOpen: true);
        async Task Upgrade() => await tls!.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = settings.Host
        }, ct);

        if (settings.Security == "ssl") await Upgrade();
        Stream stream = settings.Security == "ssl" ? tls! : network;
        await Reply(stream, ct, 220);
        string hello = await Command(stream, "EHLO workbench.local", ct, 250);
        if (settings.Security == "starttls")
        {
            if (!hello.Split('\n').Any(line => line.Equals("STARTTLS", StringComparison.OrdinalIgnoreCase)))
                throw new IOException("SMTP 服务器未提供 STARTTLS");
            await Command(stream, "STARTTLS", ct, 220);
            await Upgrade();
            stream = tls!;
            hello = await Command(stream, "EHLO workbench.local", ct, 250);
        }

        if (!string.IsNullOrEmpty(settings.Password))
        {
            string address = Base64(settings.Address);
            string password = Base64(settings.Password);
            string authentication = string.Join(' ', hello.Split('\n').Where(line => line.StartsWith("AUTH", StringComparison.OrdinalIgnoreCase)));
            if (authentication.Split(' ', '=').Contains("PLAIN", StringComparer.OrdinalIgnoreCase) &&
                !authentication.Split(' ', '=').Contains("LOGIN", StringComparer.OrdinalIgnoreCase))
            {
                await Command(stream, "AUTH PLAIN " + Base64("\0" + settings.Address + "\0" + settings.Password), ct, 235);
            }
            else
            {
                await Command(stream, "AUTH LOGIN", ct, 334);
                await Command(stream, address, ct, 334);
                await Command(stream, password, ct, 235);
            }
        }

        await Command(stream, $"MAIL FROM:<{settings.Address}>", ct, 250);
        await Command(stream, $"RCPT TO:<{settings.Address}>", ct, 250, 251);
        await Command(stream, "DATA", ct, 354);
        // 所有内容行使用 Base64，正文不可能提前结束 SMTP DATA 或注入邮件头。
        var body = Base64(summary);
        var mime = new StringBuilder()
            .Append("From: <").Append(settings.Address).Append(">\r\n")
            .Append("To: <").Append(settings.Address).Append(">\r\n")
            .Append("Date: ").Append(DateTime.UtcNow.ToString("ddd, dd MMM yyyy HH:mm:ss '+0000'", CultureInfo.InvariantCulture)).Append("\r\n")
            .Append("Message-ID: <").Append(Guid.NewGuid().ToString("N")).Append("@workbench.local>\r\n");
        for (int start = 0; start < title.Length;)
        {
            int end = Math.Min(title.Length, start + 12);
            if (end < title.Length && char.IsHighSurrogate(title[end - 1])) end--;
            mime.Append(start == 0 ? "Subject: " : " ").Append("=?UTF-8?B?")
                .Append(Base64(title[start..end])).Append("?=\r\n");
            start = end;
        }
        mime.Append("MIME-Version: 1.0\r\nContent-Type: text/plain; charset=utf-8\r\n")
            .Append("Content-Transfer-Encoding: base64\r\n\r\n");
        for (int start = 0; start < body.Length; start += 76)
            mime.Append(body, start, Math.Min(76, body.Length - start)).Append("\r\n");
        mime.Append(".");
        await Command(stream, mime.ToString(), ct, 250);
        // 邮件已经被接收，关闭会话的失败不能改变投递结果。
        using var quit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        quit.CancelAfter(TimeSpan.FromSeconds(1));
        try { await Command(stream, "QUIT", quit.Token, 221); }
        catch (Exception error) when (error is IOException or OperationCanceledException) { }
    }

    private static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    private static async Task<string> Command(Stream stream, string command, CancellationToken ct, params int[] expected)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes(command + "\r\n"), ct);
        return await Reply(stream, ct, expected);
    }

    private static async Task<string> Reply(Stream stream, CancellationToken ct, params int[] expected)
    {
        var reply = new StringBuilder();
        var buffer = new byte[1];
        for (int lineNumber = 0; lineNumber < 32; lineNumber++)
        {
            var line = new StringBuilder();
            while (line.Length < 2048 && await stream.ReadAsync(buffer, ct) == 1 && buffer[0] != '\n')
                line.Append((char)buffer[0]);
            string text = line.ToString().TrimEnd('\r');
            if (text.Length is < 4 or >= 2048 || !int.TryParse(text.AsSpan(0,3), out int code) || text[3] is not (' ' or '-'))
                throw new IOException("SMTP 响应无效");
            if (!expected.Contains(code)) throw new IOException($"SMTP 服务器拒绝请求（{code}）");
            reply.AppendLine(text[4..]);
            if (text[3] == ' ') return reply.ToString().ReplaceLineEndings("\n").TrimEnd('\n');
        }
        throw new IOException("SMTP 响应过长");
    }
}
