using FF.AgentCollaboration.Infrastructure.Processes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using FF.AgentCollaboration.Application;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Engines;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Infrastructure.Terminal;

namespace FF.AgentCollaboration.Presentation.Http;

internal sealed record TopicLeaderRequest([property: JsonRequired] string? WindowId, string? ExpectedLeaderWindowId);
internal sealed record SaveDshCredentialsRequest(string? ApiKey);

internal static class WorkbenchEndpoints
{
    internal static void Map(WebApplication app, WorkbenchStartup startup, WorkbenchLocation location)
    {
        WorkspaceFileEndpoints.Map(app, startup);
        ChatEndpoints.Map(app,startup);
        GitWorkspaceEndpoints.Map(app, startup);
        ManagedMcpEndpoints.Map(app, startup);
        ManagedSkillEndpoints.Map(app, startup);
        KnowledgeEndpoints.Map(app, startup);
        TeamEndpoints.Map(app, startup);
        AgentCommandEndpoints.Map(app, startup);
        StorageCleanupEndpoints.Map(app, startup);
        TopicCacheEndpoints.Map(app, startup);
        OutputCleanupEndpoints.Map(app, startup);
        app.MapGet("/api/initialize", startup.Status);
        app.MapPost("/api/initialize", (InitializeWorkbench paths) =>
        {
            startup.Initialize(paths);
            return Results.NoContent();
        });
        app.MapGet("/api/state", (string? topic, int? recent, Workbench workbench, HttpContext http, WorkbenchEvents events) =>
            workbench.Snapshot(topic == null ? null : WorkbenchInput.Id(topic), Math.Clamp(recent ?? 6, 1, 30),
                !http.Request.Headers.ContainsKey("X-FF-Window-Grant") && SecretEndpoints.Page(http) is { } page &&
                events.ActivePage(page.Id,page.Device)));
        app.MapGet("/api/windows/{id}/delivery", (string id, Workbench workbench) => workbench.DeliveryStatus(WorkbenchInput.Id(id)));
        app.MapPost("/api/windows/{id}/inbox/{messageId}/retry", (string id,string messageId,WorkbenchEvents events)=>
        {
            using var state=new WorkbenchStore(startup.Root);
            state.RetryStalledDelivery(WorkbenchInput.Id(id),WorkbenchInput.Id(messageId));
            events.Changed();
            return Results.NoContent();
        });
        app.MapGet("/api/messages/{id}", (string id) =>
        {
            using var state = new WorkbenchStore(startup.Root);
            return state.Preview(WorkbenchInput.Id(id));
        });
        app.MapPost("/api/messages/{id}/resend", (string id, WorkbenchEvents events) =>
        {
            using var state = new WorkbenchStore(startup.Root);
            var item = state.ResendLocal(WorkbenchInput.Id(id));
            events.Changed();
            return Results.Ok(new { item.Id });
        });
        app.MapPost("/api/windows/{id}/inbox/{messageId}/acknowledge", (string id, string messageId) =>
        {
            using var state = new WorkbenchStore(startup.Root);
            state.Acknowledge(WorkbenchInput.Id(id), WorkbenchInput.Id(messageId));
            return Results.NoContent();
        });
        app.MapPost("/api/windows/{id}/inbox/acknowledge-all", (string id) =>
        {
            using var state = new WorkbenchStore(startup.Root);
            state.AcknowledgeAll(WorkbenchInput.Id(id));
            return Results.NoContent();
        });
        app.MapGet("/api/topics", () => { using var state = new WorkbenchStore(startup.Root); return state.Topics(); });
        app.MapGet("/api/topic-folders", () => { using var state = new WorkbenchStore(startup.Root); return state.ArchiveChoices(); });
        app.MapPost("/api/topics", (TopicInput input) => { using var state = new WorkbenchStore(startup.Root); return state.SaveTopic(null, input); });
        app.MapPut("/api/topics/{id}", (string id, TopicInput input) =>
        {
            using var state = new WorkbenchStore(startup.Root);
            return state.SaveTopic(WorkbenchInput.Id(id), input);
        });
        app.MapPut("/api/topics/{id}/leader", (string id, TopicLeaderRequest input, Workbench workbench) =>
        {
            using var state = new WorkbenchStore(startup.Root);
            string topic = WorkbenchInput.Id(id);
            state.SetTopicLeader(topic, input.WindowId == null ? null : WorkbenchInput.Id(input.WindowId),
                string.IsNullOrEmpty(input.ExpectedLeaderWindowId) ? input.ExpectedLeaderWindowId : WorkbenchInput.Id(input.ExpectedLeaderWindowId));
            workbench.SyncTeamRoster(topic);
            return Results.NoContent();
        }).RequireLoopback("请在本机设置话题组长");
        app.MapPost("/api/topics/{id}/finish", (string id, Workbench workbench,CancellationToken ct) =>
            workbench.ArchiveTopic(WorkbenchInput.Id(id),null,null,ct));
        app.MapGet("/api/released-sessions", () => { using var state=new WorkbenchStore(startup.Root); return state.ReleasedSessions(); });
        app.MapPost("/api/topics/{id}/reopen", (string id) => { using var state = new WorkbenchStore(startup.Root); return state.SetFinished(WorkbenchInput.Id(id), false); });
        app.MapDelete("/api/topics/{id}", async (string id, Workbench workbench, CancellationToken cancellation) =>
        {
            await workbench.DeleteArchivedTopic(WorkbenchInput.Id(id), cancellation);
            return Results.NoContent();
        });
        app.MapGet("/api/shortcuts/{engine}", (string engine) =>
        {
            using var state = new WorkbenchStore(startup.Root);
            return state.Shortcuts(engine);
        });
        app.MapPost("/api/shortcuts/{engine}", (string engine, ChangeShortcut request) =>
        {
            using var state = new WorkbenchStore(startup.Root);
            return state.ChangeShortcuts(engine, request);
        });
        app.MapGet("/api/folders", (HttpContext context, string? path) =>
        {
            var listing = ProjectFolders.List(path);
            return new { listing.Path, listing.Parent, listing.Folders, canConfigureKnowledge = WorkbenchAccess.IsLoopback(context) };
        });
        app.MapPut("/api/project", (SelectProject request,PluginService plugins) =>
        {
            var selected = ProjectFolders.Resolve(request.Path);
            using var state = new WorkbenchStore(startup.Root);
            string mode = WorkbenchKnowledgeService.Configure(state, selected, request.KnowledgeMode, register: true);
            plugins.ReconcileProjects();
            return new { project = selected, knowledgeMode = mode };
        }).RequireLoopbackFor<SelectProject>(request=>request.KnowledgeMode != null,"请在本机设置项目知识库");
        app.MapDelete("/api/project", (string path,PluginService plugins) =>
        {
            using var state = new WorkbenchStore(startup.Root);
            string project=ProjectFolders.Resolve(path);
            state.RemoveProject(project);
            plugins.ReconcileProjects(project);
            return Results.NoContent();
        });
        app.MapPut("/api/settings/mention-shortcut", (MentionKey input) =>
        {
            using var store = new WorkbenchStore(startup.Root);
            return new { chord = store.SaveMentionShortcut(input.Chord) };
        });
        var idleSleep = app.MapGroup("/api/settings/idle-sleep").RequireFullControlPage();
        idleSleep.MapGet("", () =>
        {
            using var state = new WorkbenchStore(startup.Root);
            return new { idleSleepMinutes = state.IdleSleepMinutes() };
        });
        idleSleep.MapPut("", (IdleSleepPreference input) =>
        {
            using var state = new WorkbenchStore(startup.Root);
            return new { idleSleepMinutes = state.SaveIdleSleep(input) };
        });
        var failedTurnRetry = app.MapGroup("/api/settings/failed-turn-retry").RequireFullControlPage();
        failedTurnRetry.MapGet("", () =>
        {
            using var state = new WorkbenchStore(startup.Root);
            return new { enabled = state.AutoRetryFailedTurn() };
        });
        failedTurnRetry.MapPut("", (FailedTurnRetryPreference input, WorkbenchEvents events) =>
        {
            if (input.Enabled is not bool enabled) throw new WorkbenchError("请选择是否启用失败续办");
            using var state = new WorkbenchStore(startup.Root);
            state.SetAutoRetryFailedTurn(enabled);
            events.Changed();
            return new { enabled };
        });
        app.MapGet("/api/settings", () => { using var state = new WorkbenchStore(startup.Root); return location.Settings(state); });
        app.MapPut("/api/settings", (WorkbenchPaths input) =>
        {
            using var state = new WorkbenchStore(startup.Root);
            return location.Save(state, input);
        });
        app.MapGet("/api/environment", async (CancellationToken ct) =>
        {
            using var state = new WorkbenchStore(startup.Root);
            return await WorkbenchEnvironment.Inspect(state, location.Target, ct);
        });
        app.MapPost("/api/environment/repair", async (RepairRequest input) =>
        {
            using var state = new WorkbenchStore(startup.Root);
            if (input.Item == "data_dir") location.RefreshPendingBackup();
            await WorkbenchEnvironment.Repair(state, location.Target, input.Item);
            return Results.NoContent();
        });
        app.MapGet("/api/engines/capabilities", () => WorkbenchEnvironment.Engines.ToDictionary(name => name, name =>
        {
            using var adapter = Engine.Create(name, Directory.GetCurrentDirectory());
            return PlatformTerminalHost.Capabilities(name,adapter.Capabilities) with {
                StartupApproval = StartupApproval.For(name),
                SupportsAutoContinuation = adapter.CreatesSessionBeforeLaunch
            };
        }));
        app.MapGet("/api/engines/{engine}/account", (string engine, string project, SessionCatalog catalog, CancellationToken ct) =>
            catalog.Account(EngineNames.Require(engine), ProjectFolders.Resolve(project), ct));
        app.MapGet("/api/engines/dsh/credentials", (string? project) =>
        {
            string? folder = string.IsNullOrWhiteSpace(project) ? null : ProjectFolders.Resolve(project);
            return DeepSeekEngine.InspectCredentials(folder);
        }).RequireLoopback("请在本机查看 dsh 凭据状态");
        app.MapPost("/api/engines/dsh/credentials", (SaveDshCredentialsRequest input) =>
        {
            return DeepSeekEngine.SaveApiKey(input.ApiKey);
        }).RequireLoopback("请在本机配置 dsh 密钥");
        // 登录终端只属于此 WebSocket；离开弹窗即释放，整个过程不创建窗口、会话或 MCP 授权。
        app.MapGet("/api/engines/{engine}/login", async (string engine, string project, string? provider, HttpContext context) =>
        {
            if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
            string name = EngineNames.Require(engine), folder = ProjectFolders.Resolve(project);
            using var adapter = Engine.Create(name, folder);
            if (provider != null && (name != "zcode" || provider is not ("bigmodel" or "zai"))) throw new WorkbenchError("未知的登录方式");
            IReadOnlyList<string> args = provider == null ? adapter.LoginArguments : ["login", provider];
            using var terminal = new TerminalSession(name, EngineExecutable.FindExecutable(name), args, folder,
                "", 90, 22, () => { }, adapter.LoginEnvironment);
            await TerminalSocket.RunLogin(context, terminal, app.Lifetime.ApplicationStopping);
        });
        app.MapGet("/api/engines", async (bool? detail, CancellationToken ct) =>
        {
            if (detail == true) return Results.Json(await Task.WhenAll(WorkbenchEnvironment.Engines.Select(e => WorkbenchEnvironment.EngineDetails(e, ct))));
            return Results.Json(WorkbenchEnvironment.Engines.ToDictionary(name => name, name => EngineExecutable.TryFindExecutable(name) != null));
        });
        app.MapGet("/api/engines/{engine}/installed", async (string engine, CancellationToken ct) =>
        {
            string? path = EngineExecutable.TryFindExecutable(EngineNames.Require(engine));
            return new { ready = path != null && !string.IsNullOrWhiteSpace(await HostCommand.Version(path, ct)) };
        });
        app.MapPost("/api/engines/{engine}/install", async (string engine, CancellationToken cancellation) =>
        {
            await EngineInstallation.Install(EngineNames.Require(engine), cancellation);
            return Results.NoContent();
        });
        app.MapGet("/api/engines/{engine}/release", async (string engine, bool? refresh, CancellationToken ct) =>
        {
            string name = EngineNames.Require(engine);
            var latest = EngineReleases.Latest(name, refresh == true, ct);
            var installed = await WorkbenchEnvironment.EngineDetails(name, ct);
            string? latestVersion = await latest;
            return new { installed, latestVersion, status = EngineReleases.Compare(installed.Version, latestVersion),
                canUpdate = installed.Path != null && latestVersion != null && EngineInstallation.CanUpdate(name, installed.Path, installed.Version, latestVersion) };
        });
        app.MapPost("/api/engines/{engine}/update", async (string engine, Workbench workbench, CancellationToken ct) =>
        {
            await workbench.UpdateEngine(EngineNames.Require(engine), ct);
            return Results.NoContent();
        });
        app.MapGet("/api/models/{engine}", (string engine, string? project, SessionCatalog catalog, CancellationToken cancellation) =>
            catalog.Models(engine, project, cancellation));
        app.MapGet("/api/quota/{engine}", (string engine, string? project,string? refresh, SessionCatalog catalog, CancellationToken cancellation) =>
            catalog.Quota(engine, project, refresh == "1", cancellation));
        app.MapGet("/api/sessions/{engine}", (string engine, string? project, bool? archived, bool? includeBound,
            SessionCatalog catalog, CancellationToken cancellation) =>
            catalog.Sessions(engine, project, cancellation, archived == true, includeBound == true));
        app.MapPost("/api/windows/{id}/history/{action}", async (string id, string action, HistoryAction input,
            Workbench workbench, CancellationToken cancellation) =>
        {
            string? warning = await workbench.ChangeHistory(WorkbenchInput.Id(id), action, input, cancellation);
            return warning == null ? Results.NoContent() : Results.Ok(new { warning });
        });
        app.MapPost("/api/windows/{id}/mention", async (string id, MentionTarget input, Workbench workbench, CancellationToken ct) =>
        {
            await workbench.InsertMention(WorkbenchInput.Id(id), input, ct);
            return Results.NoContent();
        });
        app.MapGet("/api/files", (string project, string? q, CancellationToken cancellation) =>
            ProjectFolders.Files(ProjectFolders.Resolve(project), q, cancellation));
        // 独立分支入口可让新版前端在旧宿主上明确失败，避免旧宿主忽略新字段后接管原会话。
        app.MapPost("/api/windows/fork", (CreateAgent request, Workbench workbench, CancellationToken cancellation) =>
            workbench.Create(request with { ForkSession = true }, cancellation));
        app.MapPost("/api/windows", (CreateAgent request, Workbench workbench, CancellationToken cancellation) =>
            workbench.Create(request, cancellation));
        app.Map("/api/windows/{id}/terminal", (string id, HttpContext context, Workbench workbench) =>
            TerminalSocket.Run(context, workbench.Terminal(WorkbenchInput.Id(id)), app.Lifetime.ApplicationStopping));
        app.MapPost("/api/windows/{id}/inbox/{message}/restore-draft", async (string id, string message, ManualEditorDraft draft,
            Workbench workbench, CancellationToken ct) => Results.Ok(new {
                restored = await workbench.Terminal(WorkbenchInput.Id(id)).RestoreAfterDelivery(WorkbenchInput.Id(message), draft, ct)
            }));
        app.MapPost("/api/windows/{id}/input", async (string id, TerminalInput request, Workbench workbench, CancellationToken cancellation) =>
        {
            await workbench.WriteInput(WorkbenchInput.Id(id), request, cancellation);
            if (request.Draft is {} draft) return Results.Ok(new { draft.Restored });
            return Results.NoContent();
        });
        app.MapPost("/api/windows/{id}/start", async (string id, Workbench workbench, CancellationToken cancellation) =>
        {
            await workbench.Start(WorkbenchInput.Id(id), cancellation);
            return Results.NoContent();
        });
        app.MapPost("/api/windows/{id}/session", async (string id, ChangeSession request, Workbench workbench, CancellationToken cancellation) =>
        {
            await workbench.SwitchSession(WorkbenchInput.Id(id), request, cancellation);
            return Results.NoContent();
        });
        app.MapPost("/api/windows/{id}/handoff", async (string id, RequestHandoff request, Workbench workbench, CancellationToken cancellation) =>
            Results.Ok(await workbench.RequestHandoff(WorkbenchInput.Id(id), request, cancellation)))
            .RequirePage("请从工作台页面操作会话交接");
        app.MapPost("/api/windows/{id}/continuation/start", async (string id, Workbench workbench, CancellationToken cancellation) =>
        {
            await workbench.ForceContinuation(WorkbenchInput.Id(id), cancellation);
            return Results.NoContent();
        }).RequirePage("请从工作台页面操作会话接续");
        app.MapDelete("/api/windows/{id}/continuation", async (string id, Workbench workbench, CancellationToken cancellation) =>
        {
            await workbench.CancelContinuation(WorkbenchInput.Id(id), cancellation);
            return Results.NoContent();
        }).RequirePage("请从工作台页面操作会话接续");
        app.MapPut("/api/windows/{id}/config", async (string id, AgentConfiguration request, Workbench workbench, CancellationToken ct) =>
        {
            string window=WorkbenchInput.Id(id);
            await workbench.ConfigureAgent(window,request,ct);
            return Results.NoContent();
        }).RequireFullControlFor<AgentConfiguration>(request=>request.AllowPlatformUpdate.HasValue,"请在本机工作台更改此 Agent 的更新与重启权限");
        app.MapPut("/api/windows/{id}/name", (string id, RenameAgent request) =>
        {
            using var state = new WorkbenchStore(startup.Root);
            state.RenameWindow(WorkbenchInput.Id(id), WorkbenchInput.AgentName(request.Name));
            return Results.NoContent();
        });
        app.MapPut("/api/windows/{id}/auto-receive", async (string id, ChangeAutoReceive request, Workbench workbench, CancellationToken cancellation) =>
        {
            await workbench.Toggle(WorkbenchInput.Id(id), request, cancellation);
            return Results.NoContent();
        });
        app.MapPost("/api/windows/{id}/inbox/batch",async (string id,Workbench workbench,CancellationToken ct)=>
        {
            await workbench.RequestDeliveryBatch(WorkbenchInput.Id(id),ct);
            return Results.NoContent();
        });
        app.MapPost("/api/windows/{id}/approval", async (string id, OpenApproval request, Workbench workbench, CancellationToken cancellation) =>
        {
            await workbench.OpenApprovalMenu(WorkbenchInput.Id(id), request.Terminal, cancellation);
            return Results.NoContent();
        });
        app.MapPut("/api/windows/{id}/approval", async (string id, ChangeApproval request, Workbench workbench, CancellationToken cancellation) =>
        {
            await workbench.ChangeApprovalMode(WorkbenchInput.Id(id), request, cancellation);
            return Results.NoContent();
        });
        app.MapPost("/api/windows/{id}/stop", async (string id, Workbench workbench, CancellationToken cancellation) =>
        {
            await workbench.Stop(WorkbenchInput.Id(id), cancellation);
            return Results.NoContent();
        });
        app.MapPost("/api/windows/{id}/platform-control", async (string id,PlatformActionInput input,Workbench workbench,CancellationToken ct) =>
        {
            await workbench.PlatformTerminals.PlatformAction(WorkbenchInput.Id(id),input.Terminal,input.Action,input.Id,input.Value,ct,input.Model,input.Effort);
            return Results.NoContent();
        }).RequirePage("请从工作台页面操作终端");
        app.MapPut("/api/windows/{id}/dsh-controls",(string id,DshControls input)=>
            Results.Json(input.Save(startup.Root,WorkbenchInput.Id(id)))).RequireFullControlPage();
        app.MapGet("/api/windows/{id}/dsh-usage",(string id)=>
            Results.Json(DshUsage.Read(startup.Root,WorkbenchInput.Id(id)))).RequireFullControlPage();
        app.MapGet("/api/windows/{id}/platform-options",(string id,Workbench workbench)=>
            Results.Json(workbench.PlatformTerminals.PlatformOptions(WorkbenchInput.Id(id))));
        app.MapGet("/api/windows/{id}/platform-transcript",(string id,Workbench workbench)=>
            Results.Json(workbench.PlatformTerminals.Transcript(WorkbenchInput.Id(id)).Read()));
        app.MapGet("/api/windows/{id}/platform-transcript/stream",(string id,Workbench workbench,CancellationToken ct)=>
            TypedResults.ServerSentEvents(workbench.PlatformTerminals.Transcript(WorkbenchInput.Id(id)).Watch(ct)));
        app.MapDelete("/api/windows/{id}", async (string id, Workbench workbench, CancellationToken cancellation) =>
        {
            await workbench.Stop(WorkbenchInput.Id(id), cancellation, removeWindow: true);
            return Results.NoContent();
        });
    }
}

internal sealed record PlatformActionInput(string Terminal,string Action,string? Id=null,string? Value=null,string? Model=null,string? Effort=null);
