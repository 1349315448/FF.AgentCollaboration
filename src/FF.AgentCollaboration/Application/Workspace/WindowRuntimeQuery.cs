using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Engines;
using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Infrastructure.Terminal;

namespace FF.AgentCollaboration.Application;

// 只查询当前代终端，不持有或启动进程。工作台与语音地图复用相同的显示口径。
internal sealed class WindowRuntimeQuery(WindowActivityReconciler activityState,
    Func<string, TerminalSession?> find, Func<string, string?> wakeError,
    Func<string, bool> backingUp, Func<string, bool> waking)
{
    internal WindowView SnapshotWindow(AgentWindow agent,IReadOnlyList<InboxItem> inbox,bool canMerge,
        bool pendingMcp,string? continuation,(string GrantHash,long ReportedAt) task,int unsettledDeliveries=0)
    {
        var terminal = find(agent.Id);
        var (online, inputReady, activity) = terminal?.ViewState() ?? (false, false, "offline");
        var appearance=activityState.View(agent.Id,ObserveActivity(terminal,online,activity),task);
        activity=WakeActivity(agent.Id,appearance.Activity);
        var (workingMs, workingSince) = terminal?.WorkClock() ?? (null, null);
        if (online && terminal?.ControlName != null && terminal.Transcript.ActiveTurnStartedAtUtc is { } turnStart)
        {
            workingMs = Math.Max(0, (long)(DateTimeOffset.UtcNow - turnStart).TotalMilliseconds);
            workingSince = turnStart.ToString("O");
        }
        string? deliveryWait=online && !inputReady && terminal is {NativeInbox:false,Enqueue:null}
            && inbox.Any(item=>item.State=="pending") ? terminal.DeliveryWaitReason() : null;
        string? resolvedContinuation = backingUp(agent.Id) ? "backup" : continuation;
        string? continuationWait = resolvedContinuation != "queued" ? null :
            !online ? "终端离线" :
            terminal!.ViewState().Activity != "idle" ? "会话仍在工作或等待审批" :
            unsettledDeliveries > 0 ? $"有 {unsettledDeliveries} 条未确认投递" :
            !inputReady ? terminal.DeliveryWaitReason() : null;
        return new WindowView(agent with { Online = online }, terminal?.Generation, terminal?.ExitCode,
            inputReady, activity, inbox, wakeError(agent.Id), online && pendingMcp,
            terminal?.NativeInbox == true || terminal?.Enqueue != null,
            resolvedContinuation,
            workingMs, workingSince, online ? agent.ActiveTerminalMode ?? PlatformTerminalHost.DefaultMode(agent.Engine) : null,
            terminal?.FallbackReason, online ? terminal?.PlatformStatus : null,deliveryWait,
            canMerge,activity=="idle" && appearance.BackgroundWorking,agent.IdleSleeping,continuationWait);
    }

    internal static WindowActivityReconciler.Observation ObserveActivity(TerminalSession? terminal,bool online,string activity) =>
        new(online,activity,terminal?.PlatformStatus?.Phase,terminal?.GrantHash,terminal?.LastViewActivity??0,
            terminal?.ControlName!=null && terminal.Transcript.HasInProgress);

    internal WindowActivityReconciler.Observation ObserveActivity(string id)
    {
        var terminal=find(id);
        var (online,_,activity)=terminal?.ViewState() ?? (false,false,"offline");
        return ObserveActivity(terminal,online,activity);
    }

    internal object DeliveryStatus(string root,string id)
    {
        using var state=new WorkbenchStore(root);
        var agent=state.Window(id);
        var terminal = find(id);
        var (online,ready,activity)=terminal?.ViewState() ?? (false,false,"offline");
        activity=WakeActivity(id,activity);
        string channel=terminal?.ControlName!=null ? "平台协议" : terminal?.Enqueue!=null ? "原生队列"
            : terminal?.NativeInbox==true ? "MCP 通知 / PTY" : "PTY";
        string status=activity switch
        {
            "waking" => "正在唤醒",
            "offline" => "终端离线",
            "waiting" => "等待审批或交互",
            "starting" => "终端启动中",
            "working" when !ready => "会话工作中",
            _ when ready || terminal?.NativeInbox==true || terminal?.Enqueue!=null => "可接收",
            _ => terminal!.DeliveryWaitReason()
        };
        return new {channel,status,autoReceive=agent.AutoReceive,latest=state.LatestDelivery(id)};
    }

    private string WakeActivity(string id,string activity) =>
        activity is "offline" or "starting" && waking(id) ? "waking" : activity;
}
