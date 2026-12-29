using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Engines;
using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Infrastructure.Terminal;
using FF.AgentCollaboration.Shared;

namespace FF.AgentCollaboration.Application;

internal sealed class PlatformTerminalCoordinator(WorkbenchStartup startup, WorkbenchEvents events,
    Func<string,TerminalSession?> findTerminal, Func<string,TerminalSession> requireTerminal,
    Func<WorkbenchStore,TerminalSession,InboxItem,string,CancellationToken,Task> offerNative,AgentInterruptMonitor interrupts)
{
    internal ChatTraceService Traces {get;}=new(startup,events,findTerminal);
    internal void PlatformActivity(string id,string control,string activity)
    {
        var terminal=PlatformTerminal(id,control);
        if (activity is not ("working" or "idle" or "reading" or "waiting" or "starting"))
            throw new WorkbenchError("未知终端状态");
        if (terminal.ProtocolActivity!=activity)
        {
            terminal.ProtocolActivity=activity;
            terminal.NoteProtocolActivity();
            events.WindowActivity.Signal(id);
        }
        if (activity != "starting") terminal.PlatformReady = true;
        events.StateChanged();
    }

    internal void UpdatePlatformStatus(string id,string control,PlatformTerminalStatus status)
    {
        var terminal=PlatformTerminal(id,control);
        if (status.Phase is not (null or "requesting" or "thinking" or "tool" or "working" or "stalled" or "reconnecting" or "disconnected" or "startup-failed") ||
            status.Detail?.Length>(status.Phase=="startup-failed" ? PlatformTranscriptEntry.ErrorLimit : 240) ||
            status.ToolCount<0 || status.Used<0 || status.Size<0)
            throw new WorkbenchError("终端状态格式不正确");
        if (status.PendingApproval is { } approval && (approval.Id.Length!=32 ||
            !Guid.TryParseExact(approval.Id,"N",out _) || approval.Tool.Length>240 || approval.Detail.Length>1024))
            throw new WorkbenchError("审批请求格式不正确");
        if (status.Phase=="startup-failed")
        {
            if (!terminal.PlatformReady) terminal.PlatformStartupDiagnostic=status.Detail;
            return;
        }
        var previous=terminal.PlatformStatus;
        if (previous==status) return;
        terminal.PlatformStatus=status;
        if (previous?.Phase!=status.Phase || previous?.PendingApproval?.Id!=status.PendingApproval?.Id)
        {
            terminal.NoteProtocolActivity();
            events.WindowActivity.Signal(id);
            events.Wake();
        }
        if (status is {CanSteer:true,PendingApproval:null} && previous is not {CanSteer:true,PendingApproval:null})
            events.StateChanged();
        else events.RefreshState();
    }

    private TerminalSession PlatformTerminal(string id,string control) =>
        findTerminal(id) is { } terminal && control.Length>0 && terminal.ControlName==control
            ? terminal : throw new WorkbenchError("终端连接已失效",WorkbenchFailure.Forbidden);

    internal PlatformTranscriptLog Transcript(string id) =>
        requireTerminal(id) is {Online:true,ControlName:not null} terminal ? terminal.Transcript :
            throw new WorkbenchError("平台终端未启动",WorkbenchFailure.Conflict);

    internal PlatformTerminalOptions PlatformOptions(string id) =>
        requireTerminal(id) is {Online:true,ControlName:not null} terminal
            ? terminal.PlatformOptions ?? new PlatformTerminalOptions(null,[],null,[],"ask")
            : throw new WorkbenchError("平台终端未启动",WorkbenchFailure.Conflict);

    internal void UpdatePlatformOptions(string id,string control,PlatformTerminalOptions options)
    {
        var terminal=PlatformTerminal(id,control);
        static bool ValidChoices(PlatformOptionChoice[]? list) =>
            list is { Length: <= 200 } && list.All(item=>item!=null && item.Value?.Length is >0 and <=240 && item.Name?.Length<=240 && (item.Group==null || item.Group.Length<=120));
        if (!ValidChoices(options.Models) || !ValidChoices(options.Efforts) ||
            !PlatformOptionText.ValidId(options.CurrentModel,model:true) || !PlatformOptionText.ValidId(options.CurrentEffort) ||
            options.Approval is not ("auto" or "ask" or "never"))
            throw new WorkbenchError("终端可选配置格式不正确");
        terminal.PlatformOptions=options;
    }

    internal void UpdateTranscript(string id,string control,PlatformTranscriptBatch batch)
    {
        var terminal=PlatformTerminal(id,control);
        if (batch.Revision<=0 || batch.FirstId<0 || batch.Entries is not { Length:<=80 } ||
            batch.Entries.Any(entry=>entry==null || entry.Id<=0 || entry.Id<batch.FirstId ||
                entry.Kind is not ("turn" or "notice" or "divider" or "error") ||
                entry.Text?.Length>(entry.Kind=="error" ? PlatformTranscriptEntry.ErrorLimit : 400) ||
                EntryInputTooLong(entry.Input) || entry.SteeredInputs?.Length>12 ||
                entry.SteeredInputs?.Any(EntryInputTooLong)==true ||
                entry.Thought?.Length>16000 || entry.ThoughtTail?.Length>300 || entry.Answer?.Length>48000 ||
                entry.Error?.Length>PlatformTranscriptEntry.ErrorLimit ||
                entry.NoticesBeforeOutput<0 || entry.NoticesBeforeOutput>(entry.Notices?.Length??0) ||
                entry.Notices is { } notices && (entry.Kind!="turn" || notices.Length>PlatformTranscriptEntry.NoticeLimit ||
                    notices.Any(notice=>notice?.Text?.Length is not (>0 and <=PlatformTranscriptEntry.ErrorLimit))) ||
                entry.Approvals?.Length>16 || entry.Approvals?.Any(note=>note?.Length>600)==true ||
                entry.Tools?.Length>48 || entry.Tools?.Any(tool=>tool==null || tool.Id?.Length>128 || tool.Name?.Length>160 ||
                    tool.Target?.Length>180 || tool.Input?.Length>2000 || tool.Output?.Length>3000 ||
                    tool.Category is not ("read" or "write" or "command" or "collab" or "other") ||
                    tool.Status is not ("running" or "completed" or "failed"))==true))
            throw new WorkbenchError("终端对话增量格式不正确");
        bool wasInProgress = terminal.Transcript.HasInProgress;
        if (Traces.Apply(id,terminal,batch))
        {
            if (terminal.Transcript.HasInProgress != wasInProgress)
            {
                events.WindowActivity.Signal(id);
                events.StateChanged();
            }
            interrupts.PlatformBatch(id,terminal,batch);
        }
    }

    private static bool EntryInputTooLong(PlatformTurnInput? input) =>
        input?.Text?.Length>12000 || input?.Sender?.Length>120 || input?.ShortId?.Length>8;

    internal async Task PlatformAction(string id,string terminalGeneration,string action,string? requestId,string? value,CancellationToken ct,string? model=null,string? effort=null)
    {
        if (findTerminal(id) is not { } terminal || terminal.Generation!=terminalGeneration ||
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
            using var state=new WorkbenchStore(startup.Root);
            var item=state.Pending(id,WorkbenchInput.Id(requestId));
            if (item.Source!=InboxItem.PaneUser) throw new WorkbenchError("只能追加本窗格发出的消息",WorkbenchFailure.Forbidden);
            await offerNative(state,terminal,item,"manual",ct);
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
            if (value is not ("auto" or "ask" or "never")) throw new WorkbenchError("请选择审批策略");
        }
        else if (action=="options")
        {
            model=string.IsNullOrWhiteSpace(model) ? null : model.Trim();
            effort=string.IsNullOrWhiteSpace(effort) ? null : effort.Trim();
            if (model==null && effort==null) throw new WorkbenchError("请选择要切换的模型或推理档位");
            if (model?.Length>240 || effort?.Length>240) throw new WorkbenchError("模型或推理档位参数过长");
        }
        else if (action is not ("reconnect" or "interrupt")) throw new WorkbenchError("不支持的终端操作");
        if (action is "interrupt" or "interrupt-send")
        {
            using var state=new WorkbenchStore(startup.Root);
            state.TakeOverInterrupt(id,terminal.GrantHash);
        }
        try { await PlatformTerminalControl.Send(control,new(action,value,model,effort,requestId),ct); }
        finally { events.StateChanged(); }
    }
}
