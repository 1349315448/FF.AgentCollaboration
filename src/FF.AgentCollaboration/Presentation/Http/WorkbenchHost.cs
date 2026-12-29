using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using FF.AgentCollaboration.Application;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Updates;
using static FF.AgentCollaboration.Presentation.Http.WorkbenchAccess;

namespace FF.AgentCollaboration.Presentation.Http;

internal static class WorkbenchHost
{
    // Never format the exception itself: messages, arguments and source paths may contain user data.
    private static void Diagnose(string kind, Exception? error)
    {
        try
        {
            var method = error == null ? null : new System.Diagnostics.StackTrace(error, false).GetFrame(0)?.GetMethod();
            var line = $"FF_HOST {kind} {DateTimeOffset.UtcNow:O} type={error?.GetType().FullName} " +
                $"frame={method?.DeclaringType?.FullName}.{method?.Name} exit={Environment.ExitCode}";
            Console.Error.WriteLine(line);
        }
        catch (Exception) { /* A failure in the last-chance diagnostic sink must not replace the original exception. */ }
    }

    static WorkbenchHost()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Diagnose("unhandled", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
            Diagnose("unobserved", args.Exception.GetBaseException());
    }

    internal static async Task Run(string root, string[] options, bool defaultCache = false)
    {
        string? project = null;
        string? handoffs = null;
        string? knowledge = null;
        int port = 5186;
        int? lanPort = null;
        bool fixedDirectory = false;
        bool openBrowser = false;
        bool loopbackOnly = false;
        for (int index = 0; index < options.Length; index++)
        {
            if (options[index] == "--open-browser") { openBrowser = true; continue; }
            if (options[index] == "--fixed-data-dir") { fixedDirectory = true; continue; }
            if (options[index] == "--loopback-only") { loopbackOnly = true; continue; }
            if (index + 1 == options.Length) throw new WorkbenchError($"请为 {options[index]} 指定参数");
            switch (options[index])
            {
                case "--project": project = ProjectFolders.Resolve(options[index + 1]); break;
                case "--handoffs": handoffs = Path.GetFullPath(options[index + 1]); break;
                case "--knowledge":
                    string path = Path.GetFullPath(options[index + 1]);
                    knowledge = Directory.Exists(path) ? ProjectFolders.Resolve(path) : null;
                    break;
                case "--port" when int.TryParse(options[index + 1], out port) && port is >= 0 and <= 65535: break;
                case "--lan-http-port" when int.TryParse(options[index + 1], out int lan) && lan is > 0 and <= 65535: lanPort = lan; break;
                default: throw new WorkbenchError($"无效的工作台参数 {options[index]}");
            }
            index++;
        }

        if (loopbackOnly && lanPort != null) throw new WorkbenchError("仅本机监听不能同时开启局域网 HTTP");
        CollaborationSkill.Read();
        CollaborationSkill.ReadTeam(leader: true);
        CollaborationSkill.ReadTeam(leader: false);
        string initial = root;
        string? preferredCache = defaultCache ? project ?? Directory.GetCurrentDirectory() : null;
        var location = new WorkbenchLocation(initial, fixedDirectory, knowledge, preferredCache);
        using var startup = new WorkbenchStartup(location, initial, project, knowledge, handoffs);
        startup.OpenExisting();
        using var network = new FederationNetwork(startup);
        network.SelectListener(port, loopbackOnly);
        IPAddress? lanIp = null;
        if (lanPort != null)
        {
            if (lanPort == network.Port) throw new WorkbenchError("局域网 HTTP 端口须与工作台及联邦端口不同");
            lanIp = network.ActiveIp is {} active && FederationNetwork.PrivateIp(active) ? active :
                FederationNetwork.Addresses().FirstOrDefault(FederationNetwork.PrivateIp) ?? throw new WorkbenchError("局域网 HTTP 工作台需要本机私网 IPv4 地址");
        }
        using var lanAccess = new LanWorkbenchAccess(lanIp, lanPort ?? 0);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [],
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = "wwwroot"
        });
        if(UpdateSupervisor.InstallHome is string home)
            builder.Configuration.AddJsonFile(Path.Combine(home,"appsettings.json"),optional:true).AddEnvironmentVariables();
        bool rtcListener = RtcTransport.Executable(builder.Configuration) != null;
        Microsoft.AspNetCore.Server.Kestrel.Core.ListenOptions? remoteListener=null;
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Listen(IPAddress.Loopback, network.Port);
            server.Listen(IPAddress.Loopback,0,listener=>remoteListener=listener);
            if (rtcListener)
                server.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(tls =>
                    tls.ServerCertificateSelector = (_, _) => network.Certificate()));
            if (lanIp != null) server.Listen(lanIp, lanPort!.Value);
            if (network.ActiveIp != null)
                server.Listen(network.ActiveIp, network.Port, listener => listener.UseHttps(tls =>
                    tls.ServerCertificateSelector = (_, _) => network.Certificate()));
            server.Limits.MaxRequestBodySize = 300_000;
        });
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Logging.AddFilter(typeof(RemoteDevices).FullName,LogLevel.Information);
        var keyDirectory = new DirectoryInfo(Path.Combine(WorkbenchLocation.LocalData, "FF.AgentCollaboration", "signaling-keys"));
        var protection = builder.Services.AddDataProtection().SetApplicationName("FF.AgentCollaboration")
            .PersistKeysToFileSystem(keyDirectory);
        if (OperatingSystem.IsWindows()) protection.ProtectKeysWithDpapi();
        var events = new WorkbenchEvents();
        builder.Services.AddSingleton(events);
        builder.Services.AddSingleton(_=>new ChatForwarding(startup,events));
        builder.Services.AddSingleton(services=>new SecretVault(startup,events,services.GetRequiredService<IDataProtectionProvider>()));
        builder.Services.AddSingleton(services=>new SecretMcpLaunches(services.GetRequiredService<SecretVault>(),startup,
            services.GetRequiredService<ILogger<SecretMcpLaunches>>()));
        builder.Services.AddHostedService(services=>services.GetRequiredService<SecretMcpLaunches>());
        builder.Services.AddSingleton(services=>new PluginService(startup,events,services.GetRequiredService<SecretVault>(),
            services.GetRequiredService<SecretMcpLaunches>(),services.GetRequiredService<ILogger<PluginService>>()));
        builder.Services.AddSingleton(services=>new PluginToolGateway(startup,events,services.GetRequiredService<SecretVault>(),
            services.GetRequiredService<SecretMcpLaunches>()));
        builder.Services.AddSingleton(services=>new UserConfirmations(startup,events,services.GetRequiredService<PluginService>(),
            services.GetRequiredService<PluginToolGateway>(),
            services.GetRequiredService<ILogger<UserConfirmations>>()));
        builder.Services.AddSingleton<VoiceSessionService>();
        builder.Services.AddSingleton(services=>new VoiceGateway(startup,events,
            new VoiceSettings(services.GetRequiredService<IDataProtectionProvider>()),TimeProvider.System,
            services.GetRequiredService<ILogger<VoiceGateway>>(),services.GetRequiredService<Workbench>().SnapshotWindow));
        builder.Services.AddSingleton(new PrivacyLock(startup,events));
        builder.Services.AddSingleton(services=>new SmtpEmailChannel(startup,services.GetRequiredService<IDataProtectionProvider>(),
            services.GetRequiredService<ILogger<SmtpEmailChannel>>()));
        builder.Services.AddSingleton<INotificationChannel>(services=>services.GetRequiredService<SmtpEmailChannel>());
        builder.Services.AddSingleton(services=>new NotificationService(startup,events,services.GetRequiredService<INotificationChannel>(),
            services.GetRequiredService<ILogger<NotificationService>>()));
        builder.Services.AddHostedService(services=>services.GetRequiredService<NotificationService>());
        builder.Services.AddSingleton(services=>new AgentInterruptMonitor(startup,events,services.GetRequiredService<NotificationService>(),
            services.GetRequiredService<ILogger<AgentInterruptMonitor>>(),TimeProvider.System));
        builder.Services.AddSingleton(services => new SignalingSettings(startup,
            services.GetRequiredService<IDataProtectionProvider>()));
        builder.Services.AddSingleton(services=>new RemoteDevices(startup,services.GetRequiredService<SignalingSettings>(),
            services.GetRequiredService<PrivacyLock>(),events,services.GetRequiredService<IDataProtectionProvider>(),builder.Configuration,
            services.GetRequiredService<ILogger<RemoteDevices>>()));
        builder.Services.AddHostedService(services=>services.GetRequiredService<RemoteDevices>());
        builder.Services.AddSingleton(services => new RtcTransport(startup, network, builder.Configuration,
            services.GetRequiredService<SignalingSettings>(),
            services.GetRequiredService<IHostApplicationLifetime>(),events));
        builder.Services.AddSingleton(services => new FederationClient(startup, events, services.GetRequiredService<RtcTransport>(), services.GetRequiredService<Workbench>()));
        builder.Services.AddHostedService(services => services.GetRequiredService<FederationClient>());
        builder.Services.AddSingleton(_ => new SessionCatalog(startup));
        builder.Services.AddSingleton(services => new Workbench(startup, services.GetRequiredService<SessionCatalog>(), services.GetRequiredService<ILogger<Workbench>>(), events,
            services.GetRequiredService<RtcTransport>(), services.GetRequiredService<SecretMcpLaunches>(),services.GetRequiredService<AgentInterruptMonitor>()));
        builder.Services.AddHostedService(services => services.GetRequiredService<Workbench>());
        builder.Services.AddSingleton(services => new TaskSchedulerService(startup,services.GetRequiredService<Workbench>(),
            events,services.GetRequiredService<ILogger<TaskSchedulerService>>()));
        builder.Services.AddHostedService(services => services.GetRequiredService<TaskSchedulerService>());
        await using var app = builder.Build();
        _ = app.Services.GetRequiredService<PluginService>();
        var rtc = app.Services.GetRequiredService<RtcTransport>();
        var devices=app.Services.GetRequiredService<RemoteDevices>();
        using var federation = new FederationEndpoints(startup, network, events, rtc, app.Services.GetRequiredService<SignalingSettings>(), app.Services.GetRequiredService<Workbench>());
        app.UseRouting();
        app.Use(lanAccess.Invoke);
        app.UseWebSockets();

        app.Use(async (context, next) =>
        {
            // 环回监听与 Host/Origin 一起约束网站访问本机项目及引擎的入口。
            var request = context.Request;
            bool pairedLan = lanAccess.Matches(context);
            string uiHost = pairedLan ? request.Host.ToUriComponent() : $"127.0.0.1:{context.Connection.LocalPort}";
            string expectedOrigin = $"http://{uiHost}";
            try
            {
                if(context.Connection.LocalPort==remoteListener?.IPEndPoint?.Port)
                {
                    if(!IsLoopback(context) || request.Path.StartsWithSegments("/api/agent") ||
                        request.Headers.ContainsKey("X-FF-Window-Grant") ||
                        !Guid.TryParse(request.Headers["X-FF-Remote-Device"],out var device) ||
                        !devices.AuthenticateBridge(request.Headers["X-FF-Remote-Token"],device))
                    { context.Response.StatusCode=403; return; }
                    context.Items["workbench-device"]="device:"+device.ToString("N");
                }
                if (federation.Admit(context))
                {
                    context.Response.Headers.CacheControl = "no-store";
                    await next(context);
                    return;
                }
                if (network.RtcPort > 0 && context.Connection.LocalPort == network.RtcPort)
                { context.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
                if (!pairedLan && (!Equals(context.Connection.LocalIpAddress, IPAddress.Loopback) ||
                    context.Connection.RemoteIpAddress is not { } remote || !IPAddress.IsLoopback(remote) ||
                    request.Host.Host != "127.0.0.1" || request.Host.Port != context.Connection.LocalPort ||
                    (request.Headers.TryGetValue("Origin", out var origin) && origin != expectedOrigin)))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                context.Response.Headers.ContentSecurityPolicy =
                    $"default-src 'self'; style-src 'self' 'unsafe-inline'; connect-src 'self' ws://{uiHost}; img-src 'self' blob:; frame-src 'self'; frame-ancestors 'none'; object-src 'none'; base-uri 'none'";
                if (request.Path.StartsWithSegments("/api")) context.Response.Headers.CacheControl = "no-store";
                bool mutation = request.Path.StartsWithSegments("/api") && request.Method is "POST" or "PUT" or "DELETE";
                if(IsBoundRemote(context) && mutation && request.Path!="/api/page" && !request.Headers.ContainsKey("X-FF-View"))
                { context.Response.StatusCode=403; return; }
                if (request.Headers.ContainsKey("X-FF-Window-Grant") && !request.Path.StartsWithSegments("/api/agent"))
                {
                    await Results.Json(new { error = "窗口身份仅可使用 Agent 命令" },statusCode:403).ExecuteAsync(context);
                    return;
                }
                if (mutation && request.Headers.TryGetValue("X-FF-View", out var view) &&
                    (!Guid.TryParse(view, out var owner) || events.PageClosed(owner,DeviceScope(context)).IsCancellationRequested))
                {
                    await Results.Json(new { error = "工作台已在新页面打开" }, statusCode: 409).ExecuteAsync(context);
                    return;
                }
                bool sensitiveLocal = DeviceScope(context) == WorkbenchEvents.LocalDevice &&
                    (request.Path.StartsWithSegments("/ws") || context.WebSockets.IsWebSocketRequest ||
                        request.Path.StartsWithSegments("/api") && !AccessEndpoints.AllowedWhileLocked(request.Path));
                var exposure = sensitiveLocal ? events.LocalExposure : CancellationToken.None;
                if (sensitiveLocal && (events.LocalLocked || exposure.IsCancellationRequested))
                {
                    await Results.Json(new { error = "本机工作台已锁定" },statusCode:request.Path.StartsWithSegments("/api/voice")?403:423).ExecuteAsync(context);
                    return;
                }
                if (!startup.Ready.IsCompletedSuccessfully && request.Path.StartsWithSegments("/api") &&
                    request.Path != "/api/initialize" && request.Path != "/api/folders" &&
                    request.Path != "/api/page" && !(request.Path == "/api/events" && request.Query.ContainsKey("page")))
                {
                    await Results.Json(new { error = "请先完成工作台初始化" }, statusCode: 409).ExecuteAsync(context);
                    return;
                }
                using var hide = exposure.Register(context.Abort);
                await next(context);
                if (mutation && request.Path != "/api/page" && context.Response.StatusCode is >= 200 and < 300 &&
                    !request.Path.StartsWithSegments("/api/agent/platform-terminal") &&
                    !request.Path.StartsWithSegments("/api/agent/receipts") &&
                    !request.Path.StartsWithSegments("/api/agent/native-inbox"))
                {
                    if (request.RouteValues["topic"] is string ownerTopic &&
                        request.Path.StartsWithSegments($"/api/topics/{ownerTopic}/confirmations"))
                        events.Wake();
                    else if (request.Path.StartsWithSegments("/api/topics") &&
                        (request.RouteValues["topic"] ?? request.RouteValues["id"]) is string topic &&
                        Guid.TryParseExact(topic,"N",out _) &&
                        request.Path.StartsWithSegments($"/api/topics/{topic}/chat"))
                        events.TopicChanged(topic);
                    else events.Changed();
                }
            }
            catch (FederationException error) when (!context.Response.HasStarted)
            {
                await Results.Json(error.Payload, statusCode: error.Status).ExecuteAsync(context);
            }
            catch (BadHttpRequestException error) when (!context.Response.HasStarted)
            {
                await Results.Json(new { error = "请求内容无效或过大" }, statusCode: error.StatusCode).ExecuteAsync(context);
            }
            catch (WorkbenchError error) when (!context.Response.HasStarted)
            {
                await Results.Json(new { error = error.Message }, statusCode: HttpErrors.Status(error.Failure)).ExecuteAsync(context);
            }
            catch (Exception error) when (!context.Response.HasStarted)
            {
                if (request.HttpContext.RequestAborted.IsCancellationRequested) return;
                app.Logger.LogWarning("{Path} failed: {Type}", request.Path, error.GetType().Name);
                await Results.Json(new { error = HttpErrors.Error(error) }, statusCode: 503).ExecuteAsync(context);
            }
        });
        app.Use(async (context, next) =>
        {
            if(IsBoundRemote(context) && context.WebSockets.IsWebSocketRequest && !context.Request.Query.ContainsKey("page"))
            { context.Response.StatusCode=403; return; }
            if (context.WebSockets.IsWebSocketRequest && context.Request.Query.TryGetValue("page", out var value))
            {
                var closed = Guid.TryParse(value, out var id) ? events.PageClosed(id,DeviceScope(context)) : new CancellationToken(true);
                if (closed.IsCancellationRequested)
                {
                    context.Response.StatusCode = StatusCodes.Status409Conflict;
                    return;
                }
                // 冻结的浏览器可能暂时收不到 SSE，宿主仍立即分离其终端查看器。
                using var registration = closed.Register(context.Abort);
                await next(context);
                return;
            }
            await next(context);
        });
        app.Use(ApiEtagMiddleware.InvokeAsync);
        app.UseDefaultFiles();
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse=asset=>{
                // 受管更新后资源文件名会变，入口页不能复用上一版本的脚本地址。
                if(asset.File.Name.Equals("index.html",StringComparison.OrdinalIgnoreCase))
                    asset.Context.Response.Headers.CacheControl="no-store";
                else if(asset.Context.Request.Path.StartsWithSegments("/assets") &&
                    System.Text.RegularExpressions.Regex.IsMatch(asset.File.Name,@"-[A-Za-z0-9_-]{8,}\.(?:js|css|webp|svg|woff2?)$"))
                    asset.Context.Response.Headers.CacheControl="public, max-age=31536000, immutable";
                else if(asset.Context.Request.Path.StartsWithSegments("/vendor"))
                    asset.Context.Response.Headers.CacheControl="public, max-age=604800";
            }
        });

        app.MapPost("/api/page", (HttpRequest request,PrivacyLock privacy) =>
        {
            if (request.Headers["X-FF-Page"] != "open") return Results.StatusCode(403);
            if (IsBoundRemote(request.HttpContext)) privacy.LockForRemote();
            return Results.Json(events.OpenPage(DeviceScope(request.HttpContext)));
        });
        app.MapGet("/api/events/revision", () => events.Revision());
        app.MapGet("/api/events", (Guid? page,HttpContext context) => TypedResults.ServerSentEvents(
            events.Subscribe(context.RequestAborted,page,DeviceScope(context),context.Request.Query["scoped"]=="1")));
        // MCP 只提示重新读取已提交数据。该入口没有消息正文、Grant 或直接写终端的能力。
        app.MapPost("/api/events/wake", (HttpRequest request) =>
            request.Headers["X-FF-Notify"] == "1" ? Results.NoContent() : Results.StatusCode(403));
        WorkbenchEndpoints.Map(app, startup, location);
        SecretEndpoints.Map(app);
        VoiceEndpoints.Map(app);
        PluginEndpoints.Map(app);
        ScheduleEndpoints.Map(app);
        UpdateEndpoints.Map(app,startup);
        EmailEndpoints.Map(app);
        AccessEndpoints.Map(app);
        lanAccess.Map(app);
        federation.Map(app);
        app.Lifetime.ApplicationStopping.Register(() =>
        {
            try { location.RefreshPendingBackup(); }
            catch (Exception error) { app.Logger.LogWarning(error, "关闭时备份失败，下次启动将从原目录重新同步"); }
        });
        await app.StartAsync();
        int remotePort=remoteListener!.IPEndPoint!.Port;
        string address = app.Urls.Single(url => new Uri(url) is { Host: "127.0.0.1", Scheme: "http" } local && local.Port!=remotePort);
        if (rtcListener)
        {
            network.RtcPort = new Uri(app.Urls.Single(url => new Uri(url) is { Host: "127.0.0.1", Scheme: "https" })).Port;
            if (startup.Ready.IsCompletedSuccessfully) rtc.Restore();
        }
        network.Port = new Uri(address).Port;
        events.NotifyPort = new Uri(address).Port;
        startup.MarkListening();
        devices.Listening(remotePort);
        if(startup.Ready.IsCompletedSuccessfully) UpdateSupervisor.Ready(UpdateSupervisor.Version(typeof(WorkbenchHost).Assembly));
        Console.WriteLine($"FF_WORKBENCH {address}");
        if (openBrowser)
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(address) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { Console.Error.WriteLine("请在浏览器中打开上面的工作台地址。"); }
        }
        await app.WaitForShutdownAsync();
    }
}
