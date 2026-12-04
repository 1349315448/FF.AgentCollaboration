using System.Collections.Concurrent;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Engines;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Infrastructure.Terminal;

namespace FF.AgentCollaboration.Application;

// [01、04] 工作台持有原生终端实例。SQLite 中的消息在写入管道之前认领。
internal sealed partial class Workbench(WorkbenchStartup startup, SessionCatalog catalog, ILogger<Workbench> logger, WorkbenchEvents events, RtcTransport rtc) : BackgroundService
{
    internal void PlatformActivity(string id,string control,string activity)
    {
        var terminal=PlatformTerminal(id,control);
        if (activity is not ("working" or "idle" or "reading" or "waiting" or "starting"))
            throw new WorkbenchError("未知终端状态");
        terminal.ProtocolActivity=activity;
        if (activity != "starting") terminal.PlatformReady = true;
        events.Changed();
    }

    internal void UpdatePlatformStatus(string id,string control,PlatformTerminalStatus status)
    {
        var terminal=PlatformTerminal(id,control);
        if (status.Phase is not (null or "requesting" or "thinking" or "tool" or "working" or "stalled" or "reconnecting" or "disconnected") ||
            status.Detail?.Length>240 || status.ToolCount<0 || status.Used<0 || status.Size<0)
            throw new WorkbenchError("终端状态格式不正确");
        if (status.PendingApproval is { } approval && (approval.Id.Length!=32 ||
            !Guid.TryParseExact(approval.Id,"N",out _) || approval.Tool.Length>240 || approval.Detail.Length>1024))
            throw new WorkbenchError("审批请求格式不正确");
        if (terminal.PlatformStatus==status) return;
        terminal.PlatformStatus=status;
        events.RefreshPages();
    }

    private TerminalSession PlatformTerminal(string id,string control) =>
        terminals.TryGetValue(id,out var terminal) && control.Length>0 && terminal.ControlName==control
            ? terminal : throw new WorkbenchError("终端连接已失效",WorkbenchFailure.Forbidden);

    internal PlatformTranscriptLog Transcript(string id) =>
        Terminal(id) is {Online:true,ControlName:not null} terminal ? terminal.Transcript :
            throw new WorkbenchError("平台终端未启动",WorkbenchFailure.Conflict);

    internal PlatformTerminalOptions PlatformOptions(string id) =>
        Terminal(id) is {Online:true,ControlName:not null} terminal
            ? terminal.PlatformOptions ?? new PlatformTerminalOptions(null,[],null,[],"ask")
            : throw new WorkbenchError("平台终端未启动",WorkbenchFailure.Conflict);

    internal void UpdatePlatformOptions(string id,string control,PlatformTerminalOptions options)
    {
        var terminal=PlatformTerminal(id,control);
        static bool ValidChoices(PlatformOptionChoice[]? list) =>
            list is { Length: <= 200 } && list.All(item=>item!=null && item.Value?.Length is >0 and <=240 && item.Name?.Length<=240 && (item.Group==null || item.Group.Length<=120));
        if (!ValidChoices(options.Models) || !ValidChoices(options.Efforts) ||
            options.CurrentModel?.Length>240 || options.CurrentEffort?.Length>240 || options.Approval is not ("auto" or "ask"))
            throw new WorkbenchError("终端可选配置格式不正确");
        terminal.PlatformOptions=options;
    }

    internal void UpdateTranscript(string id,string control,PlatformTranscriptBatch batch)
    {
        var terminal=PlatformTerminal(id,control);
        if (batch.Revision<=0 || batch.FirstId<0 || batch.Entries is not { Length:<=80 } ||
            batch.Entries.Any(entry=>entry==null || entry.Id<=0 || entry.Id<batch.FirstId ||
                entry.Kind is not ("turn" or "notice" or "divider") || entry.Text?.Length>400 ||
                EntryInputTooLong(entry.Input) || entry.SteeredInputs?.Length>12 ||
                entry.SteeredInputs?.Any(EntryInputTooLong)==true ||
                entry.Thought?.Length>16000 || entry.ThoughtTail?.Length>300 || entry.Answer?.Length>48000 || entry.Error?.Length>400 ||
                entry.Approvals?.Length>16 || entry.Approvals?.Any(note=>note?.Length>600)==true ||
                entry.Tools?.Length>48 || entry.Tools?.Any(tool=>tool==null || tool.Id?.Length>128 || tool.Name?.Length>160 ||
                    tool.Target?.Length>180 || tool.Input?.Length>2000 || tool.Output?.Length>3000 ||
                    tool.Category is not ("read" or "write" or "command" or "collab" or "other") ||
                    tool.Status is not ("running" or "completed" or "failed"))==true))
            throw new WorkbenchError("终端对话增量格式不正确");
        terminal.Transcript.Apply(batch);
    }

    private static bool EntryInputTooLong(PlatformTurnInput? input) =>
        input?.Text?.Length>12000 || input?.Sender?.Length>120 || input?.ShortId?.Length>8;

    internal async Task PlatformAction(string id,string terminalGeneration,string action,string? requestId,string? value,CancellationToken ct,string? model=null,string? effort=null)
    {
        if (!terminals.TryGetValue(id,out var terminal) || terminal.Generation!=terminalGeneration ||
            !terminal.Online || terminal.ControlName is not { } control)
            throw new WorkbenchError("当前平台终端已切换，请刷新后重试",WorkbenchFailure.Conflict);
        if (action=="permission")
        {
            var card=terminal.PlatformStatus?.PendingApproval;
            if (requestId==null || card?.Id!=requestId || value is not ("y" or "a" or "n") ||
                value=="a" && (!card.CanAllowAlways || card.RequiresExplicitConsent))
                throw new WorkbenchError("审批已处理或选项已变更",WorkbenchFailure.Conflict);
        }
        else if (action=="steer")
        {
            if (requestId==null || terminal.PlatformStatus?.CanSteer!=true)
                throw new WorkbenchError("当前轮次不可追加",WorkbenchFailure.Conflict);
            using var state=new WorkbenchStore(Root);
            var item=state.Pending(id,WorkbenchInput.Id(requestId));
            if (item.Source!=InboxItem.PaneUser) throw new WorkbenchError("只能追加本窗格发出的消息",WorkbenchFailure.Forbidden);
            await OfferNative(state,terminal,item,"manual",ct);
        }
        else if (action=="interrupt-send")
        {
            if (requestId==null) throw new WorkbenchError("请选择要优先投递的消息");
            requestId=WorkbenchInput.Id(requestId);
        }
        else if (action=="command")
        {
            value=WorkbenchInput.Text(value,"终端指令",240);
            if (!PlatformTerminalHost.IsConversationCommand(value))
                throw new WorkbenchError("请在终端视图执行该指令");
            if (value.Equals("/reconnect",StringComparison.OrdinalIgnoreCase)) action="reconnect";
        }
        else if (action=="approval")
        {
            if (value is not ("auto" or "ask")) throw new WorkbenchError("请选择自动审批或询问审批");
        }
        else if (action=="options")
        {
            model=string.IsNullOrWhiteSpace(model) ? null : model.Trim();
            effort=string.IsNullOrWhiteSpace(effort) ? null : effort.Trim();
            if (model==null && effort==null) throw new WorkbenchError("请选择要切换的模型或推理档位");
            if (model?.Length>240 || effort?.Length>240) throw new WorkbenchError("模型或推理档位参数过长");
        }
        else if (action is not ("reconnect" or "interrupt")) throw new WorkbenchError("不支持的终端操作");
        try { await PlatformTerminalControl.Send(control,new(action,value,model,effort,requestId),ct); }
        finally { events.Changed(); }
    }

    private string Root => startup.Root;
    private readonly ConcurrentDictionary<string, TerminalSession> terminals = new();
    private readonly ConcurrentDictionary<string, string> wakeErrors = new();
    private readonly ConcurrentDictionary<string, string> waking = new();
    private readonly ConcurrentDictionary<string, byte> updatingEngines = new();
    private readonly SemaphoreSlim lifecycle = new(1);
    private int disposed;

    internal WorkbenchView Snapshot(string? topicId, int recent = 6)
    {
        using var state = new WorkbenchStore(Root);
        var pendingMcps = state.McpRevisions();
        var continuations=state.SessionContinuations().ToDictionary(job=>job.Window,job=>job.Stage);
        var windows = state.Windows().Select(agent =>
        {
            terminals.TryGetValue(agent.Id, out var terminal);
            var (online, inputReady, activity) = terminal?.ViewState() ?? (false, false, "offline");
            var (workingMs, workingSince) = terminal?.WorkClock() ?? (null, null);
            return new WindowView(agent with { Online = online }, terminal?.Generation, terminal?.ExitCode,
                inputReady, activity, state.Inbox(agent.Id), wakeErrors.GetValueOrDefault(agent.Id), online && pendingMcps.ContainsKey(agent.Id),
                terminal?.NativeInbox == true || terminal?.Enqueue != null,
                backingUpSessions.ContainsKey(agent.Id)?"backup":continuations.GetValueOrDefault(agent.Id),
                workingMs, workingSince, online ? agent.ActiveTerminalMode ?? PlatformTerminalHost.DefaultMode(agent.Engine) : null,
                terminal?.FallbackReason, online ? terminal?.PlatformStatus : null);
        }).ToArray();
        var byTopic = windows.ToLookup(w => w.Agent.TopicId);
        var topics = state.Topics().Select(topic =>
        {
            var members = byTopic[topic.Id];
            // 开机中不并入工作：话题先反映进行中与需要处理，其次是正在查看信息与成员正在启动。
            string activity = topic.Status == "finished" ? "finished" :
                members.Any(w => w.Activity == "working") ? "working" :
                members.Any(w => w.Activity == "waiting" || w.Inbox.Any(i => i.State is "pending" or "delivery_uncertain")) ? "waiting" :
                members.Any(w => w.Activity == "reading") ? "reading" :
                members.Any(w => w.Activity == "starting") ? "starting" : "idle";
            return topic with { Activity = activity };
        }).ToArray();
        var (current, projects) = state.ProjectList(topics.Select(t => t.Project).Concat(windows.Select(w => w.Agent.Project)));
        if (topicId != null && !topics.Any(topic => topic.Id == topicId)) topicId = null;
        return new(current, projects, topics, windows, topicId, topicId == null ? [] : state.Timeline(topicId, recent),
            state.MentionShortcut(), state.RecentHandoffs(), state.FederationSummary() with { Presence=rtc.Presence() },
            projects.Distinct(ProjectFolders.Comparer).ToDictionary(path => path, state.KnowledgeMode, ProjectFolders.Comparer),
            state.PendingTeamProposals(), state.GroupPairs(), BuildVersion);
    }

    private static readonly string BuildVersion =
        ((System.Reflection.AssemblyInformationalVersionAttribute?)Attribute.GetCustomAttribute(
            typeof(Workbench).Assembly,typeof(System.Reflection.AssemblyInformationalVersionAttribute)))?
            .InformationalVersion.Split('+')[0] ?? typeof(Workbench).Assembly.GetName().Version!.ToString(3);

    internal object DeliveryStatus(string id)
    {
        using var state=new WorkbenchStore(Root);
        var agent=state.Window(id);
        terminals.TryGetValue(id,out var terminal);
        var (online,ready,activity)=terminal?.ViewState() ?? (false,false,"offline");
        string channel=terminal?.ControlName!=null ? "平台协议" : terminal?.Enqueue!=null ? "原生队列"
            : terminal?.NativeInbox==true ? "MCP 通知 / PTY" : "PTY";
        string status=!online ? "终端离线" : activity switch
        {
            "waiting" => "等待审批或交互",
            "starting" => "终端启动中",
            "working" when !ready => "会话工作中",
            _ when ready || terminal?.NativeInbox==true || terminal?.Enqueue!=null => "可接收",
            _ => terminal!.DeliveryWaitReason()
        };
        return new {channel,status,autoReceive=agent.AutoReceive,latest=state.LatestDelivery(id)};
    }

    internal TerminalSession Terminal(string id) => terminals.TryGetValue(id, out var terminal)
        ? terminal : throw new WorkbenchError("终端未启动", WorkbenchFailure.NotFound);

    internal async Task UpdateEngine(string engine, CancellationToken ct)
    {
        await lifecycle.WaitAsync(ct);
        try
        {
            using var state = new WorkbenchStore(Root);
            if (state.Windows().Any(w => w.Engine == engine && terminals.TryGetValue(w.Id, out var t) && t.Online))
                throw new WorkbenchError("请先关闭使用此引擎的终端，再更新。Agent 和会话会保留。", WorkbenchFailure.Conflict);
            if (!updatingEngines.TryAdd(engine, 0)) throw new WorkbenchError("此引擎正在更新", WorkbenchFailure.Conflict);
        }
        finally { lifecycle.Release(); }
        try { await EngineInstallation.Update(engine, ct); }
        finally { updatingEngines.TryRemove(engine, out _); }
    }

    internal async Task ChangeHistory(string windowId, string action, HistoryAction input, CancellationToken ct)
    {
        if (action is not ("archive" or "restore" or "delete")) throw new WorkbenchError("未知会话操作");
        string session = WorkbenchInput.Text(input.Session, "会话 ID", 256);
        await lifecycle.WaitAsync(ct);
        try
        {
            using var state = new WorkbenchStore(Root);
            var window = state.Window(windowId);
            if (input.Engine != null) window = window with { Engine = EngineNames.Require(input.Engine) };
            using var engine = Engine.Create(window.Engine, window.Project);
            if (!engine.Capabilities.Allows(action)) throw new WorkbenchError("这个引擎不支持该会话操作");
            var history = await catalog.Sessions(window.Engine, window.Project, ct, input.Archived, includeBound: true);
            var item = history.FirstOrDefault(s => s.Id == session) ?? throw new WorkbenchError("该会话已移除，或不在当前列表中", WorkbenchFailure.Conflict);
            if (item.MayBeInUse) throw new WorkbenchError("会话已绑定或可能仍在运行，请先切换或关闭对应终端", WorkbenchFailure.Conflict);
            if ((action == "archive" && input.Archived) || (action == "restore" && !input.Archived))
                throw new WorkbenchError("会话归档状态已变化，请刷新列表", WorkbenchFailure.Conflict);
            if (engine.Capabilities.NativeArchive || action == "delete")
            {
                using var deadline = SessionCatalog.Deadline(ct);
                await engine.ChangeHistory(item.Id, action, deadline.Token);
            }
            // Copilot 无原生归档 API；仅归档标记留在工作台，删除始终由原生 CLI 执行。
            if (!engine.Capabilities.NativeArchive) state.SetArchive(window.Engine, item.Id, action == "archive");
        }
        finally { lifecycle.Release(); }
    }

    private async Task<HistorySession?> LatestSession(WorkbenchStore state, AgentWindow candidate, CancellationToken request)
    {
        using var engine = Engine.Create(candidate.Engine, candidate.Project);
        if (!engine.Capabilities.Allows("latest")) return null;
        // 原生新会话尚未绑定历史 ID 时，避免自动接管同项目的另一个在线窗格。
        if (state.Windows().Any(window => window.Id != candidate.Id && window.Engine == candidate.Engine && window.Session == null &&
            ProjectFolders.Same(window.Project, candidate.Project) && terminals.TryGetValue(window.Id, out var terminal) && terminal.Online))
            return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(request);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try { return (await catalog.Sessions(candidate.Engine, candidate.Project, deadline.Token)).FirstOrDefault(); }
        catch (Exception error) when (!request.IsCancellationRequested)
        {
            logger.LogDebug("{Engine} history lookup unavailable: {Type}", candidate.Engine, error.GetType().Name);
            return null;
        }
    }

    internal async Task<AgentWindow> Create(CreateAgent request, CancellationToken ct)
    {
        using var state = new WorkbenchStore(Root);
        var topic = state.Topic(WorkbenchInput.Id(request.Topic));
        if (request.ReleasedWindow is string previous)
        {
            var source=state.ReleasedSessions().SingleOrDefault(item=>item.WindowId==WorkbenchInput.Id(previous))
                ?? throw new WorkbenchError("找不到已释放的会话来源",WorkbenchFailure.NotFound);
            if (request.NewSession || request.ForkSession || request.Engine!=source.Engine || request.Session!=source.Session ||
                request.Project==null || !ProjectFolders.Same(request.Project,source.Project))
                throw new WorkbenchError("所选引擎、工作目录和会话必须与原记录一致");
        }
        var window = CreateCandidate(request, topic);
        var workspace=state.TaskWorkspaces().FirstOrDefault(item=>ProjectFolders.Same(item.Path,window.Project));
        if (workspace != null)
        {
            if (workspace.Topic!=topic.Id && request.ReleasedWindow==null)
                throw new WorkbenchError("该任务工作区属于其他小组",WorkbenchFailure.Forbidden);
            state.WorkspacePath(window.Project);
        }
        string? session = EmptyToNull(request.Session);
        await EngineAuthentication.Require(window.Engine, window.Project, ct);
        await lifecycle.WaitAsync(ct);
        try
        {
            if (session != null)
            {
                var history = await catalog.Sessions(window.Engine, window.Project, ct, includeBound: request.ForkSession);
                var source = history.FirstOrDefault(item => item.Id == session)
                    ?? throw new WorkbenchError("这个历史会话不属于所选项目，或已在工作台打开", WorkbenchFailure.Conflict);
                window = window with { SessionTitle = source.Name };
            }
            if (session == null && !request.NewSession)
            {
                var latest = await LatestSession(state, window, ct);
                window = window with { Session = latest?.Id, SessionTitle = latest?.Name };
            }
            state.AddWindow(window);
            try { return await Open(state, window, ct, request.ForkSession ? session : null); }
            catch
            {
                state.RemoveUnstartedWindow(window.Id);
                throw;
            }
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 19)
        {
            throw new WorkbenchError("这个 Agent 名称或原生会话已经使用", WorkbenchFailure.Conflict);
        }
        finally { lifecycle.Release(); }
    }

    private static AgentWindow CreateCandidate(CreateAgent request, WorkbenchTopic topic)
    {
        string name = WorkbenchInput.AgentName(request.Name);
        string engine = EngineNames.Require(request.Engine);
        string project = ProjectFolders.Resolve(request.Project ?? topic.Project);
        string? session = EmptyToNull(request.Session);
        if (request.NewSession && session != null) throw new WorkbenchError("请选择新建或一个历史会话");
        if (request.ForkSession && session == null) throw new WorkbenchError("请选择用于创建分支的历史会话");
        return new AgentWindow(Guid.NewGuid().ToString("N"), name, engine, project, Option(request.Model, "模型"),
            request.ForkSession ? null : session, Option(request.Effort, "推理档位"), EmptyToNull(request.Mode),
            AutoReceive: true, Online: false, TopicId: topic.Id)
        {
            TerminalMode = PlatformTerminalHost.Preference(engine, request.TerminalMode), Approval = ValidateApproval(request.Approval), Role = WorkbenchInput.AgentRole(request.Role), LaunchModelPending = true
        };
    }

    internal async Task Start(string id, CancellationToken ct, bool fromInbox = false, bool startupRecovery = false)
    {
        await lifecycle.WaitAsync(ct);
        try
        {
            using var state = new WorkbenchStore(Root);
            if (fromInbox && !state.TakeWake(id)) return;
            var window = state.Window(id);
            if (terminals.TryGetValue(id, out var existing) && existing.Online) return;
            wakeErrors.TryRemove(id, out _);
            if (startupRecovery)
            {
                if (state.Topic(window.TopicId).Status != "active" || state.DedicatedReader(id)) return;
                if (window.Session == null || window.NewSessionPending)
                    throw new WorkbenchError("尚未绑定历史会话，请手动打开并确认会话。");
                await EngineAuthentication.Require(window.Engine, window.Project, ct);
                if (!(await catalog.Sessions(window.Engine, window.Project, ct, includeBound:true)).Any(s => s.Id == window.Session && !s.NativeInUse))
                    throw new WorkbenchError("原会话不可用，请在会话管理中确认。");
            }
            if (fromInbox && window.Session != null)
            {
                var account = await EngineAuthentication.Check(window.Engine, window.Project, ct);
                if (account.Status == "signed-out") throw new WorkbenchError("请先登录引擎", WorkbenchFailure.LoginRequired);
                if (account.Status == "unavailable") throw new WorkbenchError("引擎不可用", WorkbenchFailure.Unavailable);
            }
            if (window.Session == null)
            {
                // 没有历史绑定的窗格建立自己的会话。重新打开窗格不能自动接管项目中的最近会话。
                await EngineAuthentication.Require(window.Engine, window.Project, ct);
            }
            await Open(state, window, ct, reopening: true);
            if (fromInbox) waking[id] = terminals[id].Generation;
            state.ClearWake(id);
        }
        catch (Exception error) when ((fromInbox || startupRecovery) && !ct.IsCancellationRequested)
        {
            using var state = new WorkbenchStore(Root);
            if (fromInbox) state.ClearWake(id);
            logger.LogWarning("Inbox wake failed for {WindowId}: {Reason}", id, error.GetType().Name);
            wakeErrors[id] = startupRecovery && error is WorkbenchError issue
                ? "启动恢复失败：" + issue.Message
                : error is WorkbenchError { Failure: WorkbenchFailure.LoginRequired }
                ? "自动启动失败，请先登录引擎。消息已保留。"
                : "自动启动失败，请检查引擎安装与登录状态，再点击电源键。消息已保留。";
        }
        finally { lifecycle.Release(); }
    }

    internal async Task ConfigureAgent(string id, AgentConfiguration input, CancellationToken ct)
    {
        await lifecycle.WaitAsync(ct);
        try
        {
            using var state = new WorkbenchStore(Root);
            var current = state.Window(id);
            var name = WorkbenchInput.AgentName(input.Name);
            var role = WorkbenchInput.AgentRole(input.Role);
            string engine = input.Engine == null ? current.Engine : EngineNames.Require(input.Engine);
            bool changingEngine = engine != current.Engine;
            if (state.Windows().Any(w => w.Id != id && w.TopicId == current.TopicId && string.Equals(w.Name,name,StringComparison.OrdinalIgnoreCase)))
                throw new WorkbenchError("这个话题已有同名 Agent", WorkbenchFailure.Conflict);
            var preference = PlatformTerminalHost.Preference(engine, input.TerminalMode ?? (changingEngine ? null : current.TerminalMode));
            var updated = current with {TerminalMode = preference, Name = name, Role = role, AutoStart = input.AutoStart ?? current.AutoStart,
                AllowPlatformUpdate = input.AllowPlatformUpdate ?? current.AllowPlatformUpdate};
            if (changingEngine)
            {
                if (EngineExecutable.TryFindExecutable(engine) == null) throw new WorkbenchError("请先安装所选引擎", WorkbenchFailure.Unavailable);
                using var adapter = Engine.Create(engine, current.Project);
                if (!adapter.SupportsDedicatedReader && state.DedicatedReader(id))
                    throw new WorkbenchError("所选引擎暂不支持专用审阅终端，请先关闭专用审阅");
                var mode = EmptyToNull(input.Mode);
                if (mode != null && !adapter.Capabilities.Modes.Any(m => m.Id == mode)) throw new WorkbenchError("该引擎不支持所选模式");
                updated = updated with { Engine = engine, Model = Option(input.Model,"模型"), Effort = Option(input.Effort,"推理档位"),
                    Mode = mode, Approval = ValidateApproval(input.Approval), Session = null, SessionTitle = null, NewSessionPending = true, LaunchModelPending = true };
            }
            else if (input.UpdateModel)
                updated = updated with { Model = input.Model==current.Model ? current.Model : Option(input.Model, "模型"),
                    Effort = input.Effort==current.Effort ? current.Effort : Option(input.Effort, "推理档位"), LaunchModelPending = true };
            if (input.SessionMode is not (null or "new" or "resume") || (input.SessionMode == "resume") != !string.IsNullOrWhiteSpace(input.SessionId))
                throw new WorkbenchError("请选择新建或一个历史会话");
            bool switchSession = input.SessionMode == "new" || input.SessionMode == "resume" && input.SessionId != updated.Session;
            if (switchSession)
            {
                string? session = EmptyToNull(input.SessionId);
                var binding = session == null ? null : (await catalog.Sessions(engine, current.Project, ct)).FirstOrDefault(s => s.Id == session)
                    ?? throw new WorkbenchError("会话不可用或已绑定", WorkbenchFailure.Conflict);
                updated = updated with { Session = session, SessionTitle = binding?.Name, NewSessionPending = session == null };
            }
            terminals.TryGetValue(id,out var terminal);
            bool changingMode=(preference ?? PlatformTerminalHost.DefaultMode(engine)) != (current.TerminalMode ?? PlatformTerminalHost.DefaultMode(engine));
            bool retry=input.RetryPlatform && preference=="platform" && terminal?.FallbackReason!=null;
            if (!changingEngine && !changingMode && terminal is {Online:true,ControlName:{ } control})
            {
                if (switchSession) await PlatformTerminalControl.Send(control,new(input.SessionMode!,updated.Session),ct);
                if (input.UpdateModel) await PlatformTerminalControl.Send(control,new("options",Model:updated.Model,Effort:updated.Effort),ct);
                state.SavePlatformMetadata(updated);
            }
            else if ((changingEngine || switchSession || changingMode || retry) && terminal?.Online==true)
            {
                await EngineAuthentication.Require(engine, current.Project, ct);
                await Open(state, updated, ct, restartingForSettings:true, applyConfiguration:true);
            }
            else state.SaveConfiguration(updated);
            events.Changed();
        }
        catch (SqliteException e) when (e.SqliteExtendedErrorCode == 2067)
        {
            throw new WorkbenchError("名称或会话已被其他窗口使用", WorkbenchFailure.Conflict);
        }
        finally { lifecycle.Release(); }
    }

    internal async Task SwitchSession(string id, ChangeSession request, CancellationToken ct)
    {
        string? session = EmptyToNull(request.Session);
        if (request.NewSession == (session != null)) throw new WorkbenchError("请选择新建或一个历史会话");
        using var state = new WorkbenchStore(Root);
        await lifecycle.WaitAsync(ct);
        try
        {
            var window = state.Window(id);
            await EngineAuthentication.Require(window.Engine, window.Project, ct);
            if (session != null && session != window.Session)
            {
                var history = await catalog.Sessions(window.Engine, window.Project, ct);
                var chosen = history.FirstOrDefault(item => item.Id == session)
                    ?? throw new WorkbenchError("这个历史会话不属于所选项目，或已在工作台打开", WorkbenchFailure.Conflict);
                window = window with { SessionTitle = chosen.Name };
            }
            if (session != null && state.Windows().Any(other => other.Id != id && other.Engine == window.Engine && other.Session == session))
                throw new WorkbenchError("这个历史会话已在工作台打开", WorkbenchFailure.Conflict);
            if (session != null && session == window.Session && terminals.TryGetValue(id, out var current) && current.Online)
                return;

            if (!terminals.TryGetValue(id, out var active) || !active.Online)
            {
                state.SaveConfiguration(window with { Session = session, SessionTitle = session == null ? null : window.SessionTitle,
                    NewSessionPending = request.NewSession });
                events.Changed();
                return;
            }
            if (active.ControlName is { } control)
            {
                await PlatformTerminalControl.Send(control,new(request.NewSession?"new":"resume",session),ct);
                events.Changed();
                return;
            }
            await Open(state, window with { Session = session }, ct, restartingForSettings:true);
        }
        finally { lifecycle.Release(); }
    }

    private async Task<AgentWindow> Open(WorkbenchStore state, AgentWindow window, CancellationToken ct, string? forkSource = null,
        bool reopening = false, bool restartingForSettings = false, ShareSettings? shareOnRestart = null, bool applyConfiguration = false, SessionContinuation? continuation = null, string? nativeFallback = null)
    {
        terminals.TryGetValue(window.Id, out var previous);
        if (reopening && previous != null) window = TrackCopilotSession(state, window, previous);
        if (updatingEngines.ContainsKey(window.Engine)) throw new WorkbenchError("此引擎正在更新，请稍后打开", WorkbenchFailure.Conflict);
        using var engine = Engine.Create(window.Engine, window.Project);
        RequireSessionOperation(window, engine.Capabilities, forkSource != null ? "fork" : window.Session == null ? "new" : "resume");
        // 原生终端只接收一次显式启动选项，之后继续使用其会话的设置。
        bool applyModel = window.LaunchModelPending;
        bool reader = state.DedicatedReader(window.Id);
        if (shareOnRestart != null) reader = shareOnRestart.RestrictedTerminal(reader);
        string mode = window.TerminalMode ?? PlatformTerminalHost.DefaultMode(window.Engine);
        string? fallback = nativeFallback;
        if (mode == "platform" && reader)
            fallback = "专用审阅窗口使用原生终端的只读工具策略。";
        if (mode=="platform" && forkSource!=null && window.Engine is "qoder" or "codebuddy")
            fallback="本次从历史会话分叉使用原生终端，创建后可在设置切回平台终端。";
        if (fallback == null && mode == "platform" && !reader && window.Engine != "dsh")
            fallback = await PlatformTerminalHost.Probe(window,ct);
        if (fallback != null) mode = "native";
        window = window with { ActiveTerminalMode = mode };
        string? newTitle = null;
        if (window.Session == null)
        {
            newTitle = continuation?.Title ?? state.Topic(window.TopicId).Name + "-" + window.Name;
            window = window with { SessionTitle = newTitle };
            if (forkSource!=null || (engine.CreatesSessionBeforeLaunch && (mode!="platform" || window.Engine=="dsh")))
            {
                using var timeout = SessionCatalog.Deadline(ct);
                // 先关闭建立会话的 RPC 进程，再由窗格的终端取得该会话的写入权。
                using var creator = Engine.Create(window.Engine, window.Project);
                string id = await creator.NewSession(newTitle, applyModel ? window.Model : null, forkSource, timeout.Token);
                if (SameSession(id, forkSource) || !engine.ValidSessionId(id)) throw new WorkbenchError("引擎未返回独立的会话编号", WorkbenchFailure.Unavailable);
                window = window with { Session = id };
            }
        }
        else if (window.SessionTitle == null)
        {
            // 升级前的窗口只保存了会话 ID。仅在打开该窗口时补取一次已有标题。
            using var lookup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lookup.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                var history = await catalog.Sessions(window.Engine, window.Project, lookup.Token, includeBound: true);
                window = window with { SessionTitle = history.FirstOrDefault(item => item.Id == window.Session)?.Name };
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                logger.LogDebug("Session title unavailable: {Type}", error.GetType().Name);
            }
        }
        if (window.Session is { } session)
        {
            if (state.Windows().Any(other => other.Id != window.Id && other.Engine == window.Engine && SameSession(other.Session, session)))
                throw new WorkbenchError("此会话已绑定其他窗格，请在会话管理中选择另一个会话", WorkbenchFailure.Conflict);
            var binding = state.Window(window.Id);
            bool alreadyInThisPane = previous?.Online == true && binding.Engine == window.Engine && SameSession(binding.Session, session);
            if (!alreadyInThisPane && engine.HasNativeWriter(session))
                throw new WorkbenchError("此会话正在另一个终端使用，请关闭那个终端后重试", WorkbenchFailure.Conflict);
        }
        var grant = WorkbenchStore.NewGrant();
        var mcp = new EngineMcp(Root, "workbench-mcp", grant, window.Engine is "claude" or "codebuddy" ? [CollaborationTools.Receive] : [], events.NotifyPort);
        using var launchTimeout = SessionCatalog.Deadline(ct);
        var forLaunch = applyModel || mode=="platform" ? window : window with { Model = null, Effort = null };
        if (window.Approval != null && window.Engine is not ("copilot" or "cursor") && StartupApproval.For(window.Engine) is { } policy)
        {
            forLaunch = forLaunch with { Mode = window.Approval == "ask" ? policy.Ask : policy.Auto };
        }
        bool reopeningEmpty = reopening && newTitle == null && window.Session != null && window.Engine switch {
            "claude" => restartingForSettings && !ClaudeHistory.HasConversation(window.Project, window.Session, ct),
            "qoder" => !(await engine.ListSessions(launchTimeout.Token, false)).Any(s => s.Id == window.Session),
            _ => false
        };
        if (reopeningEmpty)
        {
            // Qoder 首轮前没有会话文件。关闭再打开时可复用原编号，已有记录仍交给原生恢复。
            bool unused = previous?.CanReopenEmpty ?? engine is QoderEngine;
            if (!unused || (engine is QoderEngine qoder && qoder.HasTranscript(window.Session!)))
                throw new WorkbenchError("未找到可恢复的原生对话内容，请核对会话记录", WorkbenchFailure.Conflict);
            newTitle = window.SessionTitle ?? state.Topic(window.TopicId).Name + "-" + window.Name;
        }
        if (reader && !engine.SupportsDedicatedReader) throw new WorkbenchError("当前引擎暂不支持专用审阅终端");
        long revision = state.McpRevisions().GetValueOrDefault(window.Id);
        if (!reader)
        {
            if(window.Engine is "claude" or "zcode")
            {
                bool claude=window.Engine=="claude";
                string extra=claude?EngineSkillRoots.ClaudeOverlay(Root,window.Project):EngineSkillRoots.ZCodeGlobal(Root);
                if(Directory.Exists(extra) && state.Skills().Any(s=>s.Enabled && (s.Engines.Length==0 || s.Engines.Contains(window.Engine)) &&
                    (claude ? s.ProjectPath!=null && ProjectFolders.Same(s.ProjectPath,window.Project) : s.Scope=="global")))
                {
                    TopicArchive.CheckPath(extra);
                    mcp=mcp with {ExtraSkillRoot=extra};
                }
            }
            var candidates = state.ManagedMcps().Where(m => m.Applies(window.Engine,window.Project) && McpConfig.Supports(window.Engine,m.Transport)).ToList();
            if (candidates.Count > 0)
            {
                var names=NativeMcpInventory.Reserved(window.Engine,window.Project);
                if(!names.Contains(null)) mcp=mcp with { Managed=candidates.Where(m=>!names.Contains(m.Name)).ToArray() };
            }
        }
        if(reader) forLaunch=forLaunch with {Approval=null, Mode=window.Engine switch
            { "codex" or "traecli"=>"on-request","copilot"=>null,"cursor"=>"ask",_=>"plan" }};
        var launch = mode == "platform" && window.Engine != "dsh" ? PlatformTerminalHost.Launch(forLaunch,mcp,engine) : await engine.PrepareTerminal(forLaunch, mcp, newTitle, forkSource, reopening, launchTimeout.Token);
        var environment = new Dictionary<string,string>(launch.Environment ?? new Dictionary<string,string>(),
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        string? controlName = mode == "platform" ? "ff-pane-"+Guid.NewGuid().ToString("N") : null;
        if (controlName != null) environment[PlatformTerminalControl.Variable] = controlName;
        environment["FF_AGENT_PORT"] = events.NotifyPort?.ToString() ?? "";
        environment["PATH"] = AppContext.BaseDirectory + Path.PathSeparator +
            (environment.GetValueOrDefault("PATH") ?? Environment.GetEnvironmentVariable("PATH"));
        launch = launch with { Environment = environment };
        if(reader && window.Engine is "codex" or "traecli") launch.Arguments.AddRange(["--sandbox","read-only"]);
        if(reader && window.Engine=="copilot")
        {
            string plugin = Path.Combine(AppContext.BaseDirectory,"plugins","copilot","ff-agent-cli");
            launch.Arguments.AddRange(["--mode=plan","--plugin-dir",plugin,"--available-tools","view","grep","glob","ff_agent_command"]);
        }
        string executable=mode=="platform" ? Environment.ProcessPath! : EngineExecutable.FindExecutable(window.Engine);
        if(OperatingSystem.IsWindows() && mcp.Managed.Count>0)
        {
            var command=FF.AgentCollaboration.Infrastructure.Windows.WindowsCommand.Resolve(executable,launch.Arguments);
            int limit=Path.GetFileName(command.FileName).Equals("cmd.exe",StringComparison.OrdinalIgnoreCase)?8191:32766;
            if(command.Arguments.Length+command.FileName.Length+3>limit)
                throw new WorkbenchError("此引擎的启动参数超过 Windows 长度限制，请缩短或停用部分托管 MCP 后重试");
        }
        if (previous != null)
        {
            if (restartingForSettings && previous.Online)
                await previous.CloseForSettingsChange(() =>
                {
                    if (continuation!=null)
                    {
                        if (!previous.CanDeliver(true) || previous.ViewState().Activity!="idle")
                            throw new WorkbenchError("需要等当前会话空闲后接续",WorkbenchFailure.Conflict);
                        state.StartContinuation(continuation,window.Session!);
                    }
                    else state.Offline(window.Id);
                }, reopeningEmpty, ct);
            else
            {
                state.Offline(window.Id);
                await Task.Run(previous.Dispose);
            }
            RememberUnusedQwen(state, state.Window(window.Id), previous);
        }
        var previousBinding = state.Window(window.Id);
        bool nativeQwen = mode == "native" && window.Engine == "qwen";
        bool trackUnusedQwen = nativeQwen && forkSource == null && window.Session is { } qwenSession &&
            (previousBinding.Session == null || state.IsUnusedQwenSession(window.Id, qwenSession));
        if (nativeQwen) state.SetUnusedQwenSession(window.Id, null);
        // 撤销旧进程的窗口凭据后，才能发布与新进程启动参数相符的共享权限。
        if (shareOnRestart != null) state.SetShare(window.Id, shareOnRestart);
        if (applyConfiguration) state.StartConfigured(window, grant);
        else state.Start(window, grant);
        try
        {
            string cwd=ProjectFolders.Same(state.LogicalProject(window.Project),window.Project) ?
                ProjectFolders.Resolve(window.Project) : state.WorkspacePath(window.Project);
            terminals[window.Id] = new TerminalSession(window.Engine, executable, launch.Arguments,
                cwd, grant, 100, 30, events.Changed, launch.Environment, engine.SubmissionReceipts(window))
                { ControlName = controlName, FallbackReason = fallback, NativeInbox = launch.NativeInbox, Enqueue = launch.Enqueue,
                    AppliedLaunchModel = applyModel, TracksUnusedQwen = trackUnusedQwen };
            state.AppliedMcps(window.Id, revision);
            return window with { Online = true };
        }
        catch
        {
            if (applyConfiguration) state.SaveConfiguration(previousBinding);
            state.RestoreSession(previousBinding);
            if (shareOnRestart != null) throw new WorkbenchError("协作设置已保存，终端启动失败。请检查引擎后点击电源键重试。", WorkbenchFailure.Unavailable);
            throw;
        }
    }

    private static void RequireSessionOperation(AgentWindow window, EngineCapabilities capabilities, string operation)
    {
        if (!capabilities.Allows(operation))
            throw new WorkbenchError("这个引擎不支持所选的会话操作");
        if (window.Mode != null && !capabilities.Modes.Any(mode => mode.Id == window.Mode))
            throw new WorkbenchError("这个引擎不支持所选的初始模式");
    }

    private static bool SameSession(string? first, string? second) => first != null && second != null &&
        (first == second || (Guid.TryParse(first, out var left) && Guid.TryParse(second, out var right) && left == right));

    private AgentWindow TrackCopilotSession(WorkbenchStore state, AgentWindow window, TerminalSession terminal)
    {
        if (window.PlatformInbox || window.Engine != "copilot" || !window.Online || !terminal.Online) return window;
        var chosen = CopilotHistory.SwitchedSession(window.Project, window.Session, terminal.OwnsProcess);
        if (chosen == null || !state.TrackCopilotSession(window, chosen.Id, chosen.Name)) return window;
        events.RefreshPages();
        return window with { Session = chosen.Id, SessionTitle = chosen.Name };
    }

    private static string? EmptyToNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static string? ValidateApproval(string? value) => value is null or "ask" or "auto" ? value : throw new WorkbenchError("请选择需要审批或自动审批");

    internal async Task ChangeApprovalMode(string id, ChangeApproval request, CancellationToken ct)
    {
        await lifecycle.WaitAsync(ct);
        try
        {
            using var state = new WorkbenchStore(Root);
            var window = state.Window(id);
            if (StartupApproval.For(window.Engine) == null) throw new WorkbenchError("请使用此引擎的原生审批设置");
            terminals.TryGetValue(id, out var current);
            if ((current?.Online == true ? current.Generation : null) != request.Terminal)
                throw new WorkbenchError("终端状态已变化，请重新选择", WorkbenchFailure.Conflict);
            bool skip = window.Engine == "antigravity" && request.Approval == "skip-permissions";
            if (skip && (current is {Online:true,ControlName:not null} || window.TerminalMode == "platform"))
                throw new WorkbenchError("完全放行需要 Antigravity 原生终端");
            string? policy = skip ? null : ValidateApproval(request.Approval) ?? throw new WorkbenchError("请选择审批模式");
            string? mode = skip ? "skip-permissions" : window.Mode == "skip-permissions" ? null : window.Mode;
            bool modeChanged = mode != window.Mode;
            window = window with { Approval = policy, Mode = mode };
            if (current is {Online:true,ControlName:{ } control})
            {
                await PlatformTerminalControl.Send(control,new("approval",policy),ct);
                events.Changed(); return;
            }
            if (window.Engine == "antigravity" && current?.Online == true && !request.Restart)
            {
                // 原生审批能在当前终端调整；保存下次启动策略时保留正在运行的对话。
                state.SaveConfiguration(window);
                events.Changed();
                return;
            }
            if (window.Session == null) await EngineAuthentication.Require(window.Engine, window.Project, ct);
            if (request.Restart && current?.Online == true && window.Engine == "antigravity" && window.Session == null)
                throw new WorkbenchError("当前会话尚未绑定，请在终端用 Shift+Tab 切换模式，或先保存启动设置");
            await Open(state, window, ct, reopening: true, restartingForSettings: true, applyConfiguration: modeChanged);
        }
        finally { lifecycle.Release(); }
    }
    internal async Task<bool> ConfigureSharing(string id, ShareSettings input, CancellationToken ct)
    {
        input.Validate();
        await lifecycle.WaitAsync(ct);
        try
        {
            using var state = new WorkbenchStore(Root);
            var window = state.Window(id);
            if (input.Enabled) state.ExternalLeader(window.TopicId, window.Id);
            bool current = state.DedicatedReader(id);
            using var engine = Engine.Create(window.Engine, window.Project);
            if (input.RestrictedTerminal(current) && !engine.SupportsDedicatedReader)
                throw new WorkbenchError("当前引擎暂不支持专用审阅终端");
            if (input.RestrictedTerminal(current) != current)
            {
                terminals.TryGetValue(id, out var terminal);
                var generation = terminal?.Online == true ? terminal.Generation : null;
                if (generation != input.RestartTerminal)
                    throw new WorkbenchError("当前终端已变化，请重新确认保存并重启", WorkbenchFailure.Conflict);
                if (generation != null)
                {
                    await Open(state, window, ct, reopening: true, restartingForSettings: true, shareOnRestart: input);
                    return true;
                }
            }
            state.SetShare(id, input);
            return false;
        }
        finally { lifecycle.Release(); }
    }

    private static string? Option(string? option, string label)
    {
        string? value = EmptyToNull(option);
        if (value != null && (value.Length > 140 || value.StartsWith('-') ||
            value.Any(character => !(char.IsAsciiLetterOrDigit(character) || "._:/-()".Contains(character)))))
            throw new WorkbenchError($"{label}格式不正确");
        return value;
    }

    internal async Task Stop(string id, CancellationToken ct, bool removeWindow = false)
    {
        await lifecycle.WaitAsync(ct);
        try
        {
            using var state = new WorkbenchStore(Root);
            var window = state.Window(id);
            if (terminals.TryGetValue(id, out var terminal)) TrackCopilotSession(state, window, terminal);
            state.StopWindow(id);
            await DisposeTerminal(id);
            if (terminal != null && !removeWindow) RememberUnusedQwen(state, window, terminal);
            if (removeWindow)
            {
                state.Close(id);
                if (window.IsLeader) SyncTeamRoster(window.TopicId);
            }
        }
        finally { lifecycle.Release(); }
    }

    internal async Task<WorkbenchTopic> ArchiveTopic(string id,string? grant,string? summary,CancellationToken ct)
    {
        await lifecycle.WaitAsync(ct);
        try
        {
            using var state=new WorkbenchStore(Root);
            if (grant!=null)
            {
                var caller=state.Caller(grant);
                if (caller.TopicId!=id || caller.DedicatedReadOnly)
                    throw new WorkbenchError("当前窗口无权归档此小组",WorkbenchFailure.Forbidden);
            }
            var windows=state.Windows().Where(w=>w.TopicId==id).ToArray();
            foreach (var w in windows)
                if (terminals.TryGetValue(w.Id,out var terminal)) TrackCopilotSession(state,w,terminal);
            state.SetFinished(id,true,summary);
            foreach (var w in windows)
            {
                state.StopWindow(w.Id);
                await DisposeTerminal(w.Id);
            }
            state.ReleaseArchivedWindows(id);
            return state.Topic(id);
        }
        finally { lifecycle.Release(); events.Changed(); }
    }

    internal async Task DeleteArchivedTopic(string id, CancellationToken ct)
    {
        await lifecycle.WaitAsync(ct);
        try
        {
            using var state = new WorkbenchStore(Root);
            foreach (var window in state.DeleteArchivedTopic(id)) await DisposeTerminal(window);
        }
        finally { lifecycle.Release(); events.Changed(); }
    }

    private async Task DisposeTerminal(string id)
    {
        wakeErrors.TryRemove(id, out _);
        waking.TryRemove(id, out _);
        if (terminals.TryRemove(id, out var terminal)) await Task.Run(terminal.Dispose);
    }

    internal async Task Toggle(string id, ChangeAutoReceive request, CancellationToken ct)
    {
        if ((request.Enabled is null && request.Mode is null) || request.Mode is not (null or "queued" or "immediate"))
            throw new WorkbenchError("请选择排队接收或立即发送");
        await lifecycle.WaitAsync(ct);
        try
        {
            using var state = new WorkbenchStore(Root);
            state.Window(id);
            state.AutoReceive(id, request.Enabled, request.Mode);
            if (request.Enabled == false) state.ClearWake(id);
            events.Changed();
        }
        finally { lifecycle.Release(); }
    }

    // 同一把生命周期锁保护会话切换与插入，避免向刚更换的原生会话写入旧选择。
    internal async Task InsertMention(string id, MentionTarget selection, CancellationToken ct)
    {
        await lifecycle.WaitAsync(ct);
        try
        {
            var source = Terminal(id);
            if (!source.Online || source.Generation != selection.SourceTerminal)
                throw new WorkbenchError("窗口已离线或切换会话，请重新选择", WorkbenchFailure.Conflict);
            using var store = new WorkbenchStore(Root);
            if (selection.TargetId == HandoffService.AllMembers)
            {
                store.RequireBroadcastLeader(store.Window(id));
                await source.Input(Encoding.UTF8.GetBytes(HandoffService.AllMembers + " "), ct);
                return;
            }
            string targetId = WorkbenchInput.Id(selection.TargetId);
            if (id == targetId) throw new WorkbenchError("请选择另一个 Agent");
            string topic = store.Window(id).TopicId;
            if (selection.TargetTerminal==null && store.GroupRecipients(topic,id).FirstOrDefault(member=>member.Key==targetId) is {} grouped)
            {
                if (!grouped.Online) throw new WorkbenchError("常驻协作成员已离线，请重新选择",WorkbenchFailure.Conflict);
                await source.Input(Encoding.UTF8.GetBytes("@"+grouped.Key+" "),ct);
                return;
            }
            var remotes = store.RemoteRecipients(topic,id).ToList();
            var contacts = store.ReturnContacts(id);
            var sender = store.Window(id);
            if (selection.TargetTerminal == null) store.ExternalLeader(sender.TopicId,sender.Id);
            string address;
            if (selection.TargetTerminal == null && contacts.FirstOrDefault(c=>c.Id==targetId) is { } contact)
            {
                if (!contact.Online || !contact.CanMention) throw new WorkbenchError("该回信联系人当前不可提及",WorkbenchFailure.Conflict);
                address = contact.Id;
            }
            else if (selection.TargetTerminal == null)
            {
                var peer = remotes.FirstOrDefault(r => r.Id == targetId && r.Online && r.Connected)
                    ?? throw new WorkbenchError("外部 Agent 已离线或授权已变更，请重新选择", WorkbenchFailure.Conflict);
                address = peer.Id;
            }
            else
            {
                var peer = store.Window(targetId);
                if (!store.CanContact(sender,peer))
                    throw new WorkbenchError("当前收件 Agent 不在可联系范围内",WorkbenchFailure.Forbidden);
                if (selection.TargetTerminal.Length > 0)
                {
                    var target = Terminal(targetId);
                    if (!target.Online || target.Generation != selection.TargetTerminal)
                        throw new WorkbenchError("窗口已离线或切换会话，请重新选择", WorkbenchFailure.Conflict);
                }
                bool qualify = topic != peer.TopicId || peer.Name == "全部" || remotes.Any(r => r.AgentName.Equals(peer.Name, StringComparison.OrdinalIgnoreCase))
                    || contacts.Any(c=>c.Name.Equals(peer.Name,StringComparison.OrdinalIgnoreCase));
                address = qualify ? store.Topic(peer.TopicId).Name + "/" + peer.Name : peer.Name;
            }
            await source.Input(Encoding.UTF8.GetBytes("@" + address + " "), ct);
        }
        finally { lifecycle.Release(); }
    }

    internal async Task WriteInput(string id, TerminalInput request, CancellationToken ct)
    {
        var terminal = Terminal(id);
        if (request.MessageId != null)
        {
            using var state = new WorkbenchStore(Root);
            var message = state.Pending(id, WorkbenchInput.Id(request.MessageId));
            if (request.AutomaticDraft && (request.Draft == null || terminal.Enqueue != null || terminal.NativeInbox ||
                !state.Automatic().Any(item => item.Id == message.Id)))
                throw new WorkbenchError("此消息当前不能自动投递",WorkbenchFailure.Conflict);
            if (terminal.Enqueue != null)
            {
                bool immediate = state.Window(id).ReceiveMode == "immediate";
                if (immediate && !terminal.CanDeliver(true) && await DeliverCompatible(state, terminal, message, false, true, ct)) return;
                await EnqueueNative(state, terminal, message, false, immediate, ct);
            }
            else if (terminal.NativeInbox) await OfferNative(state, terminal, message, "manual", ct);
            else if (!await DeliverCompatible(state, terminal, message, request.AutomaticDraft && message.Source != InboxItem.PaneUser,
                state.Window(id).ReceiveMode == "immediate", ct, manualClick: !request.AutomaticDraft, draft: request.Draft))
                throw new WorkbenchError("等待终端可接收；人工草稿和审批会保留", WorkbenchFailure.Conflict);
            return;
        }
        if (string.IsNullOrEmpty(request.Text) || request.Text.Length > 8192 || request.Text.Any(char.IsControl))
            throw new WorkbenchError("只能插入单行文本");
        await terminal.Input(Encoding.UTF8.GetBytes(request.Text), ct);
    }

    internal async Task OpenApprovalMenu(string id, string generation, CancellationToken ct)
    {
        await lifecycle.WaitAsync(ct);
        try
        {
            var terminal = Terminal(id);
            if (terminal.Generation != generation) throw new WorkbenchError("终端已切换，请重新选择审批模式", WorkbenchFailure.Conflict);
            using var store = new WorkbenchStore(Root);
            var window = store.Window(id);
            using var engine = Engine.Create(window.Engine, window.Project);
            if (string.IsNullOrEmpty(engine.ApprovalKeys)) throw new WorkbenchError("请使用此引擎的原生审批设置");
            await terminal.OpenApprovalMenu(engine.ApprovalKeys, ct);
        }
        finally { lifecycle.Release(); }
    }

    private async Task EnqueueNative(WorkbenchStore state, TerminalSession terminal, InboxItem message, bool automatic, bool immediate, CancellationToken ct)
    {
        await lifecycle.WaitAsync(ct);
        try
        {
            if (!terminal.Online || !terminals.TryGetValue(message.Target, out var current) || current != terminal) return;
            if (message.Source == "peer-mailbox") await state.BeginPeerAudit(message.Id, ct);
            if (!state.ClaimMessage(message.Id, automatic, immediate)) return;
            waking.TryRemove(new KeyValuePair<string,string>(message.Target, terminal.Generation));
            events.RefreshPages();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                bool received = await terminal.EnqueueWithReceipt(message, timeout.Token);
                if (received) terminal.NoteReading();
                if (received) state.FinishMessage(message.Id, "delivered");
                else state.MarkNativeQueued(message.Id);
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or System.ComponentModel.Win32Exception)
            {
                state.FinishMessage(message.Id, "delivery_uncertain");
                throw new IOException("未获得原生会话收件确认，请核对后再决定是否重发", error);
            }
            finally { events.Changed(); }
        }
        finally { lifecycle.Release(); }
    }

    private async Task OfferNative(WorkbenchStore state, TerminalSession terminal, InboxItem message, string mode, CancellationToken ct)
    {
        if (message.NativeOffer == mode || message.NativeOffer is "manual" or "deferred" or "deferred-automatic" or "priority") return;
        if (message.Source == "peer-mailbox") await state.BeginPeerAudit(message.Id,ct);
        if (!state.OfferNativeMessage(message,mode)) return;
        waking.TryRemove(new KeyValuePair<string,string>(message.Target, terminal.Generation));
        terminal.NoteReading();
        events.Changed();
    }

    private async Task<bool> DeliverCompatible(WorkbenchStore state, TerminalSession terminal, InboxItem message,
        bool automatic, bool immediate, CancellationToken ct, bool manualClick = false, ManualEditorDraft? draft = null)
    {
        if (draft == null && !terminal.CanDeliver(!manualClick, immediate)) return false;
        if (message.Source == "peer-mailbox") await state.BeginPeerAudit(message.Id, ct);
        bool pointer = message.NeedsPtyPointer || immediate && !terminal.CanDeliver(!manualClick);
        bool claimed = false;
        try
        {
            bool delivered = await terminal.Deliver(message, !manualClick, () =>
            {
                claimed = state.ClaimMessage(message.Id, automatic, immediate, pointer);
                if (claimed)
                {
                    waking.TryRemove(new KeyValuePair<string,string>(message.Target, terminal.Generation));
                    terminal.NoteReading();
                    events.RefreshPages();
                }
                return claimed;
            }, ct, immediate, draft, pointer);
            if (delivered && !pointer) state.FinishMessage(message.Id, "delivered");
            return delivered;
        }
        catch (NativeQueueAcceptedException) when (claimed)
        {
            if (!pointer) state.MarkNativeQueued(message.Id);
            return true;
        }
        catch
        {
            if (claimed && !pointer) state.FinishMessage(message.Id, "delivery_uncertain");
            throw;
        }
        finally
        {
            if (claimed && pointer) state.MarkPointerSent(message.Id);
            if (claimed) events.Changed();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await startup.Ready.WaitAsync(stoppingToken);
        await startup.Listening.WaitAsync(stoppingToken);
        // 同一连接的 data_version 可识别老版本 MCP 提交或通知丢失的情况。
        await RestoreStartupAgents(stoppingToken);
        using var state = new WorkbenchStore(Root);
        long version = state.DataVersion;
        using var fallback = new Timer(_ => events.Wake(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        using var reviewStop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var deliveries = new Dictionary<string, Task>();
        var reviewing = ReviewUncertainDeliveries(reviewStop.Token);
        var tracking = MonitorCopilotSessions(reviewStop.Token);
        events.Wake();
        try
        {
            while (await events.WaitAsync(stoppingToken))
            {
                long current = state.DataVersion;
                if (current != version) events.RefreshPages();
                version = current;
                var windows = state.Windows().ToDictionary(w => w.Id);
                if (state.ReconcileNativeClaims() > 0) events.RefreshPages();
                await ContinueSessions(state,stoppingToken);
                if (await state.CheckPeerAudits(id=>terminals.TryGetValue(id,out var t)?t.ViewState().Activity:"offline",stoppingToken))
                    events.RefreshPages();
                foreach (var window in windows.Values)
                    if (window.Online && terminals.TryGetValue(window.Id, out var terminal) && !terminal.Online)
                        await ReleaseExited(state, window.Id, terminal, stoppingToken);
                foreach (var id in state.WakeTargets())
                {
                    await Start(id, stoppingToken, fromInbox: true);
                    events.RefreshPages();
                }
                foreach (var (target, delivery) in deliveries.Where(pair => pair.Value.IsCompleted).ToArray())
                {
                    deliveries.Remove(target);
                    await delivery;
                }
                foreach (var entry in state.Automatic())
                {
                    if (!windows.TryGetValue(entry.Target, out var recipient) || !terminals.TryGetValue(entry.Target, out var terminal)) continue;
                    if (!terminal.Online) continue;
                    if (!deliveries.ContainsKey(entry.Target))
                        deliveries[entry.Target] = DeliverNext(recipient, terminal, entry, reviewStop.Token);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            reviewStop.Cancel();
            try { await Task.WhenAll(deliveries.Values.Append(reviewing).Append(tracking)); }
            catch (OperationCanceledException) when (reviewStop.IsCancellationRequested) { }
        }
    }

    private async Task DeliverNext(AgentWindow recipient, TerminalSession terminal, InboxItem entry, CancellationToken ct)
    {
        using var state = new WorkbenchStore(Root);
        try
        {
            if (state.IsContinuationHandoff(entry.Id))
            {
                if (!recipient.PlatformInbox && !terminal.CanDeliver(true)) return;
                if (terminal.Enqueue!=null) await EnqueueNative(state,terminal,entry,false,false,ct);
                else if (terminal.NativeInbox && entry.NativeOffer==null) await OfferNative(state,terminal,entry,"manual",ct);
                else if (!terminal.NativeInbox || state.AwaitingCompatibility(entry.Id))
                    await DeliverCompatible(state,terminal,entry,false,false,ct);
            }
            else if (terminal.Enqueue != null)
            {
                bool paneInput = entry.Source == InboxItem.PaneUser;
                bool immediate = paneInput || recipient.ReceiveMode == "immediate";
                // Codex queue schedules a follow-up. Enter in a confirmed busy editor can steer this turn.
                if (immediate && !terminal.CanDeliver(true) &&
                    await DeliverCompatible(state, terminal, entry, !paneInput, true, ct)) return;
                if (terminal.CanQueueNative(immediate))
                    await EnqueueNative(state, terminal, entry, !paneInput, immediate, ct);
            }
            else if (entry.Source == InboxItem.PaneUser)
            {
                // Clicking Send in this pane explicitly requests delivery even when automatic inbox polling is off.
                if (terminal.NativeInbox && entry.NativeOffer == null)
                {
                    await OfferNative(state,terminal,entry,"manual",ct);
                }
                else if (!terminal.NativeInbox || state.AwaitingCompatibility(entry.Id))
                    await DeliverCompatible(state,terminal,entry,false,true,ct);
                await TrySteer(recipient,terminal,entry,ct);
            }
            else if (terminal.NativeInbox)
            {
                if (entry.NativeOffer != null && state.AwaitingCompatibility(entry.Id))
                    await DeliverCompatible(state, terminal, entry, entry.NativeOffer != "manual", recipient.ReceiveMode == "immediate", ct);
                // 原生收件是持久队列，开机中也可以先登记，由 CLI 就绪后自行领取。
                else if (recipient.PlatformInbox || recipient.ReceiveMode == "immediate" ||
                    terminal.ViewState().Activity is "idle" or "starting")
                {
                    await OfferNative(state, terminal, entry, recipient.ReceiveMode, ct);
                    await TrySteer(recipient,terminal,entry,ct);
                }
            }
            else await DeliverCompatible(state, terminal, entry, entry.NativeOffer != "manual", recipient.ReceiveMode == "immediate", ct);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException)
        {
            logger.LogWarning("Delivery outcome for {Message} could not be confirmed ({Reason})", entry.Id, error.Message);
        }
    }

    private async Task TrySteer(AgentWindow recipient,TerminalSession terminal,InboxItem item,CancellationToken ct)
    {
        if (!recipient.AutoReceive || recipient.ReceiveMode!="immediate" || item.NativeOffer is "deferred" or "deferred-automatic" or "priority" ||
            terminal.ControlName is not { } control ||
            terminal.ProtocolActivity!="working" || terminal.PlatformStatus?.PendingApproval!=null) return;
        string action=terminal.PlatformStatus?.CanSteer==true ? "steer" : "interrupt-send";
        try { await PlatformTerminalControl.Send(control,new(action,Id:item.Id),ct); events.Changed(); }
        catch (WorkbenchError error) when (error.Failure is WorkbenchFailure.Conflict or WorkbenchFailure.Unavailable)
        { logger.LogDebug("Busy delivery was deferred for {Message}",item.Id); }
    }

    private async Task MonitorCopilotSessions(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        var copilotLogs = new Dictionary<string,(string? Session,long Size,long Modified)>();
        while (await timer.WaitForNextTickAsync(ct))
        {
            await TrackCopilotSessions(ct);
            if (!terminals.Values.Any(t=>t.Online)) { copilotLogs.Clear(); continue; }
            using var db = new WorkbenchStore(Root);
            var active=db.Windows().Where(w=>w.Online && w.ActiveTerminalMode!="platform" &&
                w.Engine is ("codex" or "copilot") && w.Session!=null).ToArray();
            foreach (var old in copilotLogs.Keys.Except(active.Select(w=>w.Id)).ToArray()) copilotLogs.Remove(old);
            foreach (var w in active)
            {
                try
                {
                    var stamp=copilotLogs.GetValueOrDefault(w.Id);
                    if (w.SessionModel==null) stamp=default;
                    var model=w.Engine=="codex" ? CodexEngine.SessionModel(w.Session!) : CopilotHistory.SessionModel(w.Session!,ref stamp);
                    if (w.Engine=="copilot") copilotLogs[w.Id]=stamp;
                    if (db.ObserveModel(w,model)) events.RefreshPages();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException or WorkbenchError or InvalidOperationException)
                { logger.LogDebug("Native model observation deferred for {Window}",w.Id); }
            }
        }
    }

    private async Task TrackCopilotSessions(CancellationToken ct)
    {
        if (!terminals.Values.Any(terminal => terminal.IsTrackingCopilot) || !await lifecycle.WaitAsync(0, ct)) return;
        try
        {
            using var state = new WorkbenchStore(Root);
            foreach (var window in state.Windows().Where(window => window.Engine == "copilot" && window.Online))
                if (terminals.TryGetValue(window.Id, out var terminal)) TrackCopilotSession(state, window, terminal);
        }
        catch (SqliteException error) { logger.LogDebug(error, "Copilot session observation deferred"); }
        finally { lifecycle.Release(); }
    }

    private async Task ReviewUncertainDeliveries(CancellationToken ct)
    {
        // 独立于投递循环，其他窗格的长粘贴不会拖住待核对消息。
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        using var state = new WorkbenchStore(Root);
        while (await timer.WaitForNextTickAsync(ct))
            foreach (var terminal in terminals.Values)
                try
                {
                    foreach (string message in await terminal.ReconcileReceipts(state.NeedsDeliveryReview, ct))
                    {
                        if (state.ConfirmLateReceipt(message)) events.RefreshPages();
                        terminal.RemoveReceipt(message);
                    }
                }
                catch (Exception error) when (error is IOException or ObjectDisposedException or SqliteException)
                {
                    logger.LogDebug("Delivery review deferred: {Type}", error.GetType().Name);
                }
    }

    private async Task ReleaseExited(WorkbenchStore state, string id, TerminalSession expected, CancellationToken ct)
    {
        await lifecycle.WaitAsync(ct);
        try
        {
            if (terminals.TryGetValue(id, out var terminal) && ReferenceEquals(terminal, expected) && !terminal.Online)
            {
                bool retryNative=terminal.ControlName!=null && terminal.ExitCode is 76 or 77 or 78 or 79;
                bool wasWaking=waking.TryRemove(new KeyValuePair<string,string>(id, terminal.Generation));
                var window=state.Window(id);
                if (wasWaking && state.Inbox(id).Any(i => i.State == "pending"))
                {
                    wakeErrors[id] = "自动启动的终端已退出。请检查引擎登录状态后重新打开，消息已保留。";
                    state.StopWindow(id);
                }
                else state.Offline(id);
                await Task.Run(() => ReleaseInBackground(id, terminal));
                RememberUnusedQwen(state, window, terminal);
                if (retryNative && window.Engine!="dsh")
                {
                    if (terminal.ExitCode==78) PlatformTerminalHost.InvalidateProbe(window.Engine);
                    try
                    {
                        string? reason = window.TerminalMode=="native" ? null : terminal.ExitCode switch {
                            76 => (window.Engine == "copilot" ? CopilotAcpMode.Unsupported : $"{window.Engine} 未确认运行模式 {window.Mode}")+"，已使用原生终端。",
                            77 => "请在原生终端完成引擎登录，然后重试平台终端。",
                            _ => "引擎未接受平台终端协议，已切换到原生终端。"
                        };
                        await Open(state,window,ct,reopening:true,nativeFallback:reason);
                        if (wasWaking) waking[id]=terminals[id].Generation;
                        wakeErrors.TryRemove(id,out _);
                    }
                    catch (Exception error) when (!ct.IsCancellationRequested)
                    { logger.LogWarning("Native fallback failed for {Window}: {Type}",id,error.GetType().Name); wakeErrors[id]="原生终端也未能打开，请核对引擎与原会话。"; }
                    events.RefreshPages();
                    return;
                }
                if (window.Engine=="codex" && window.Session!=null && terminal.ExitedOnAccountRouting())
                {
                    if (!terminal.RoutingRetried)
                    {
                        try
                        {
                            await Open(state,window with { LaunchModelPending=terminal.AppliedLaunchModel },ct,reopening:true);
                            var retry=terminals[id];
                            retry.RoutingRetried=true;
                            if (wasWaking) waking[id]=retry.Generation;
                            wakeErrors.TryRemove(id,out _);
                            events.RefreshPages();
                            return;
                        }
                        catch (Exception error) when (!ct.IsCancellationRequested)
                        {
                            logger.LogWarning("Codex routing retry failed for {WindowId}: {Type}",id,error.GetType().Name);
                        }
                    }
                    wakeErrors[id]="Codex 读取账户时连接工作区路由超时。请检查本机网络或代理，再点击电源键重试原会话。";
                }
                else if (terminal.PlatformStartupError(window.Engine) is { } reason)
                    wakeErrors[id] = reason;
                events.RefreshPages();
            }
        }
        finally { lifecycle.Release(); }
    }

    private static void RememberUnusedQwen(WorkbenchStore state, AgentWindow window, TerminalSession terminal)
    {
        if (terminal.TracksUnusedQwen && terminal.CanReopenEmpty && !terminal.HasKeyboardInput && window.Session is { } session)
            state.SetUnusedQwenSession(window.Id, session);
    }

    // 后台清理一个已离线的窗格失败时，其余原生会话仍应继续工作。手动关闭或启动可重试。
    private void ReleaseInBackground(string id, TerminalSession terminal)
    {
        try { terminal.Dispose(); }
        catch (Exception error) when (error is WorkbenchError or System.ComponentModel.Win32Exception or IOException)
        {
            logger.LogWarning(error, "Could not finish closing terminal {WindowId}", id);
        }
    }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        base.Dispose();
        foreach (var (id, terminal) in terminals) ReleaseInBackground(id, terminal);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (startup.Ready.IsCompletedSuccessfully && !cancellationToken.IsCancellationRequested)
            await TrackCopilotSessions(cancellationToken);
    }
}
