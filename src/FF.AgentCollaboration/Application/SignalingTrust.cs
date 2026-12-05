using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Application;

/// <summary>以部署时带外交付的公钥指纹信任信令服务，普通证书续期不改变信任关系。</summary>
internal sealed class SignalingTrust
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan AddressTimeout = TimeSpan.FromSeconds(2);
    private readonly byte[]? expected;
    private readonly IPAddress? connectAddress;
    internal Uri Origin { get; }
    internal string? Fingerprint { get; }
    internal string? ConnectAddress => connectAddress?.ToString();
    internal bool HasFingerprint => expected != null;
    internal string Identity => Origin.AbsoluteUri + "|" + (Fingerprint ?? "ca");

    private SignalingTrust(Uri origin, byte[]? expected, IPAddress? connectAddress)
    {
        Origin = origin;
        this.expected = expected;
        Fingerprint = expected == null ? null : Convert.ToHexString(expected);
        this.connectAddress = connectAddress;
    }

    internal static SignalingTrust? Parse(string? endpoint, string? pin, string? connectAddress = null)
    {
        if (string.IsNullOrWhiteSpace(endpoint) && string.IsNullOrWhiteSpace(pin) && string.IsNullOrEmpty(connectAddress)) return null;
        if (endpoint?.Length > 512 || !Uri.TryCreate(endpoint, UriKind.Absolute, out var origin) || origin.Scheme != Uri.UriSchemeHttps ||
            origin.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            origin.Port == 0 || origin.AbsolutePath != "/" ||
            origin.UserInfo.Length != 0 || origin.Query.Length != 0 || origin.Fragment.Length != 0)
            throw new WorkbenchError("信令服务器地址须为 HTTPS 域名或 IP 地址，可带端口");
        const string consoleLabel = "FF_SIGNALING_SPKI_SHA256";
        string? fingerprint = pin?.Trim();
        if (fingerprint?.StartsWith(consoleLabel, StringComparison.OrdinalIgnoreCase) == true)
            fingerprint = fingerprint[consoleLabel.Length..];
        if (fingerprint != null) fingerprint = string.Concat(fingerprint.Where(ch => !char.IsWhiteSpace(ch)));
        if (string.IsNullOrWhiteSpace(pin) && origin.HostNameType != UriHostNameType.Dns)
            throw new WorkbenchError("使用 IP 地址时必须填写信令服务器的公钥指纹");
        if (!string.IsNullOrWhiteSpace(pin) && (fingerprint?.Length != 64 || !fingerprint.All(char.IsAsciiHexDigit)))
            throw new WorkbenchError("请填写信令服务器输出的 64 位十六进制公钥指纹");
        IPAddress? target = null;
        if (!string.IsNullOrEmpty(connectAddress))
        {
            if (connectAddress.Length > 64 || connectAddress.Any(char.IsWhiteSpace) || connectAddress.Contains('[') ||
                Uri.CheckHostName(connectAddress) is not (UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
                !IPAddress.TryParse(connectAddress, out target) ||
                target.AddressFamily == AddressFamily.InterNetwork && target.ToString() != connectAddress)
                throw new WorkbenchError("直连 IP 必须是 IPv4 或 IPv6 地址，端口请填在服务地址中");
            if (origin.HostNameType != UriHostNameType.Dns && !target.Equals(IPAddress.Parse(origin.IdnHost)))
                throw new WorkbenchError("服务地址已经是 IP，请留空直连 IP 或填写相同地址");
        }
        return new SignalingTrust(origin, string.IsNullOrEmpty(fingerprint) ? null : Convert.FromHexString(fingerprint), target);
    }

    internal async Task<string?> Check(CancellationToken ct)
    {
        string? certificateError = null;
        using var client = CreateClient((_, certificate, _, errors) =>
            (certificateError = CertificateError(certificate, errors)) == null);
        try
        {
            using var response = await client.GetAsync("status", HttpCompletionOption.ResponseHeadersRead, ct);
            return response.StatusCode == HttpStatusCode.NoContent ? null :
                $"信令健康接口返回 HTTP {(int)response.StatusCode}，请核对服务地址和反向代理。";
        }
        catch (HttpRequestException error) { return certificateError ?? DescribeConnectionFailure(error); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return "连接信令服务器超时，请检查网络后重试。"; }
    }

    internal HttpClient CreateClient(RemoteCertificateValidationCallback? validate = null) => new(CreateHandler(validate))
    {
        BaseAddress = new Uri(Origin, "/api/signaling/v1/"), Timeout = ConnectTimeout
    };

    private SocketsHttpHandler CreateHandler(RemoteCertificateValidationCallback? validate) => new()
    {
        UseCookies = false,
        UseProxy = false,
        AllowAutoRedirect = false,
        ConnectTimeout = ConnectTimeout,
        ConnectCallback = ConnectTcp,
        SslOptions = new SslClientAuthenticationOptions
        {
            TargetHost = Origin.IdnHost,
            RemoteCertificateValidationCallback = validate ?? Validate
        }
    };

    private async ValueTask<Stream> ConnectTcp(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var endpoint = context.DnsEndPoint;
        var literal = connectAddress ?? (IPAddress.TryParse(endpoint.Host, out var address) ? address : null);
        var addresses = literal != null ? [literal] : await Dns.GetHostAddressesAsync(endpoint.Host, ct);
        SocketException? last = null;
        foreach (var candidate in addresses.OrderBy(ip => ip.AddressFamily != AddressFamily.InterNetwork))
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(AddressTimeout);
            Socket? socket = new(candidate.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(candidate, endpoint.Port), attempt.Token);
                var stream = new NetworkStream(socket, ownsSocket:true);
                socket = null;
                return stream;
            }
            catch (SocketException error) { last = error; }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { last = new((int)SocketError.TimedOut); }
            finally { socket?.Dispose(); }
        }
        ct.ThrowIfCancellationRequested();
        throw last ?? new SocketException((int)SocketError.HostNotFound);
    }

    internal sealed class Connection(ClientWebSocket socket, HttpMessageInvoker invoker) : IDisposable
    {
        internal ClientWebSocket Socket { get; } = socket;

        public void Dispose()
        {
            Socket.Dispose();
            invoker.Dispose();
        }
    }

    private async Task<Connection> ConnectWebSocket(Uri uri, ClientWebSocket socket, CancellationToken ct,
        RemoteCertificateValidationCallback? validate = null)
    {
        var invoker = new HttpMessageInvoker(CreateHandler(validate));
        var connection = new Connection(socket, invoker);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ConnectTimeout);
        try
        {
            await socket.ConnectAsync(uri, invoker, timeout.Token);
            return connection;
        }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested)
        {
            connection.Dispose();
            throw new WebSocketException("信令 WebSocket 连接超时", error);
        }
        catch { connection.Dispose(); throw; }
    }

    internal Task<Connection> Open(string room, string ticket, CancellationToken ct, bool relay = false)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + ticket);
        var uri = new UriBuilder(Origin) { Scheme = "wss", Port = Origin.Port,
            Path = "/api/signaling/v1/rooms/" + room + (relay ? "/relay" : "/connect") }.Uri;
        return ConnectWebSocket(uri, socket, ct);
    }

    private bool Validate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors) =>
        CertificateError(certificate, errors) == null;

    private string? CertificateError(X509Certificate? certificate, SslPolicyErrors errors)
    {
        if (certificate == null) return "信令服务器未提供 TLS 证书。";
        if ((errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
            return "信令证书与服务地址不匹配，请核对域名或 IP。";
        if ((errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
            return "无法验证信令服务器的 TLS 证书。";
        if (expected == null && errors != SslPolicyErrors.None)
            return "信令证书不受本机系统信任，请检查证书链或填写公钥指纹。";
        using var leaf = new X509Certificate2(certificate);
        var now = DateTime.UtcNow;
        if (now < leaf.NotBefore.ToUniversalTime() || now >= leaf.NotAfter.ToUniversalTime())
            return "信令证书不在有效期内，请核对证书和本机时间。";
        return expected == null || CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(leaf.PublicKey.ExportSubjectPublicKeyInfo()))
            ? null : "信令公钥指纹不匹配，请核对已保存的指纹。";
    }

    private static string DescribeConnectionFailure(Exception error)
    {
        string? tlsError = null;
        bool endedEarly = false;
        for (Exception? cause = error; cause != null; cause = cause.InnerException)
        {
            if (cause is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } or
                SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain })
                return "无法解析信令服务器地址，请核对域名和 DNS。";
            if (cause is SocketException socket)
                return socket.SocketErrorCode switch
                {
                    SocketError.ConnectionReset or SocketError.ConnectionAborted =>
                        $"信令连接被重置或中止（{socket.SocketErrorCode}），请检查 VPN/TUN 路由或为域名填写直连 IP。",
                    SocketError.ConnectionRefused => "信令服务器拒绝 TCP 连接，请检查 HTTPS 端口和监听配置（ConnectionRefused）。",
                    SocketError.NetworkUnreachable or SocketError.HostUnreachable =>
                        $"无法到达信令服务器，请检查网络路由或直连 IP（{socket.SocketErrorCode}）。",
                    SocketError.TimedOut => "连接信令服务器超时，请检查路由、防火墙和端口（TimedOut）。",
                    _ => $"无法连接信令服务器，请检查地址和网络（{socket.SocketErrorCode}）。"
                };
            if (cause is OperationCanceledException or TimeoutException)
                return "连接信令服务器超时，请检查网络后重试。";
            if (cause is System.ComponentModel.Win32Exception { NativeErrorCode: unchecked((int)0x8009030E) })
                return "信令 TLS 握手失败，本机 TLS 未能取得可用凭据（0x8009030E）。";
            if (cause is AuthenticationException or HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError })
                tlsError = "与信令服务器的 TLS 握手失败，请检查反向代理的 HTTPS 配置和本机 TLS。";
            endedEarly |= cause is IOException;
        }
        if (endedEarly) return tlsError != null
            ? "信令 TLS 握手被提前中断，请检查反向代理 HTTPS 配置和 VPN/TUN 路由。"
            : "信令服务器提前关闭连接，请检查反向代理和网络。";
        return tlsError ?? "无法连接信令服务器，请检查地址和网络。";
    }

    internal async Task<Connection> OpenPortal(Guid room,string issuer,string guestHash,CancellationToken ct)
    {
        var socket=new ClientWebSocket();
        string? certificateError = null;
        socket.Options.CollectHttpResponseDetails=true;
        socket.Options.SetRequestHeader("X-Lx-Service-Key",issuer);
        socket.Options.SetRequestHeader("X-FF-Guest-Hash",guestHash);
        var uri=new UriBuilder(Origin) {Scheme="wss",Port=Origin.Port,Path=$"/api/portal/{room:N}/host"}.Uri;
        try
        {
            return await ConnectWebSocket(uri, socket, ct, (_, certificate, _, errors) =>
                (certificateError = CertificateError(certificate, errors)) == null);
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is WebSocketException or HttpRequestException)
        {
            var status = socket.HttpStatusCode;
            var reason = certificateError ?? (status switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "信令拒绝远程配对注册，请核对签发密钥和 WebSocket 转发。",
                HttpStatusCode.Conflict => "信令配对房间暂不可用，请稍后重试。",
                HttpStatusCode.SwitchingProtocols or 0 => DescribeConnectionFailure(error),
                _ => $"信令配对注册返回 HTTP {(int)status}，请检查 WebSocket 转发。"
            });
            throw new WorkbenchError(reason, WorkbenchFailure.Unavailable);
        }
    }

    internal string StunUrl(int port) => $"stun:{(Origin.HostNameType==UriHostNameType.IPv6 ? Origin.Host : Origin.IdnHost)}:{port}";

    internal string? PortalStunUrl(ClientWebSocket socket)
    {
        if (socket.HttpResponseHeaders is not { } headers || !headers.TryGetValue("X-FF-Stun-Port",out var values))
            return StunUrl(Origin.Port);
        return int.TryParse(values.FirstOrDefault(),NumberStyles.None,CultureInfo.InvariantCulture,out int port) && port is >0 and <=65535
            ? StunUrl(port) : null;
    }
}
