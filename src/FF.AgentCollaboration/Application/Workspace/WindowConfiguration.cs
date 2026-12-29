using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Engines;
using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Infrastructure.Terminal;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Shared;

namespace FF.AgentCollaboration.Application;

internal static class WindowConfiguration
{
    internal static AgentWindow CreateCandidate(CreateAgent request, WorkbenchTopic topic)
    {
        string name = WorkbenchInput.AgentName(request.Name);
        string engine = EngineNames.Require(request.Engine);
        string project = ProjectFolders.Resolve(request.Project ?? topic.Project);
        string? session = EmptyToNull(request.Session);
        if (request.NewSession && session != null) throw new WorkbenchError("请选择新建或一个历史会话");
        if (request.ForkSession && session == null) throw new WorkbenchError("请选择用于创建分支的历史会话");
        return new AgentWindow(Guid.NewGuid().ToString("N"), name, engine, project, Option(request.Model, "模型", model: true),
            request.ForkSession ? null : session, Option(request.Effort, "推理档位"), EmptyToNull(request.Mode),
            AutoReceive: true, Online: false, TopicId: topic.Id)
        {
            TerminalMode = PlatformTerminalHost.Preference(engine, request.TerminalMode), Approval = ValidateApproval(engine,request.Approval), Role = WorkbenchInput.AgentRole(request.Role), LaunchModelPending = true
        };
    }

    internal static string? EmptyToNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    internal static string? ValidateApproval(string engine,string? value) =>
        value is null or "ask" or "auto" || (value=="never" && engine is "codex" or "traecli")
            ? value : throw new WorkbenchError("请选择此引擎支持的审批模式");

    private static string? Option(string? option, string label, bool model = false)
    {
        string? value = EmptyToNull(option);
        if (value != null && !PlatformOptionText.ValidId(value, model))
            throw new WorkbenchError($"{label}格式不正确");
        return value;
    }

    // 由调用方持有原生命周期锁并复用当前存储连接。此处只准备候选，不切会话、不落库。
    internal static async Task<(AgentWindow Window, bool SwitchSession)> Prepare(
        WorkbenchStore state, AgentWindow current, AgentConfiguration input, SessionCatalog catalog, CancellationToken ct)
    {
        var id = current.Id;
        var name = WorkbenchInput.AgentName(input.Name);
        var role = WorkbenchInput.AgentRole(input.Role);
        string engine = input.Engine == null ? current.Engine : EngineNames.Require(input.Engine);
        bool changingEngine = engine != current.Engine;
        if (state.Windows().Any(w => w.Id != id && w.TopicId == current.TopicId && string.Equals(w.Name,name,StringComparison.OrdinalIgnoreCase)))
            throw new WorkbenchError("这个话题已有同名 Agent", WorkbenchFailure.Conflict);
        var preference = PlatformTerminalHost.Preference(engine, input.TerminalMode ?? (changingEngine ? null : current.TerminalMode));
        var updated = current with {TerminalMode = preference, Name = name, Role = role, AutoStart = input.AutoStart ?? current.AutoStart,
            AllowPlatformUpdate = input.AllowPlatformUpdate ?? current.AllowPlatformUpdate,
            AutoBatch = input.AutoBatch ?? current.AutoBatch};
        if (changingEngine)
        {
            if (EngineExecutable.TryFindExecutable(engine) == null) throw new WorkbenchError("请先安装所选引擎", WorkbenchFailure.Unavailable);
            using var adapter = Engine.Create(engine, current.Project);
            if (!adapter.SupportsDedicatedReader && state.DedicatedReader(id))
                throw new WorkbenchError("所选引擎暂不支持专用审阅终端，请先关闭专用审阅");
            var mode = EmptyToNull(input.Mode);
            if (mode != null && !adapter.Capabilities.Modes.Any(m => m.Id == mode)) throw new WorkbenchError("该引擎不支持所选模式");
            updated = updated with { Engine = engine, Model = Option(input.Model,"模型", model: true), Effort = Option(input.Effort,"推理档位"),
                Mode = mode, Approval = ValidateApproval(engine,input.Approval), Session = null, SessionTitle = null, NewSessionPending = true, LaunchModelPending = true };
        }
        else if (input.UpdateModel)
            updated = updated with { Model = input.Model==current.Model ? current.Model : Option(input.Model, "模型", model: true),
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
        return (updated, switchSession);
    }
}
