using System.Text.Json;
using System.Collections.Concurrent;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Engines;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace FF.AgentCollaboration.Application;

internal sealed partial class Workbench
{
    internal async Task<object> RequestHandoff(string id, RequestHandoff input, CancellationToken ct)
    {
        string? note = string.IsNullOrWhiteSpace(input.Note) ? null : WorkbenchInput.Text(input.Note, "补充交接重点", 2000);
        string? title = string.IsNullOrWhiteSpace(input.Title) ? null : WorkbenchInput.Text(input.Title, "新会话标题", 120);
        string? summary = string.IsNullOrWhiteSpace(input.Summary) ? null : WorkbenchInput.Text(input.Summary, "交接摘要", 12000);
        await lifecycle.WaitAsync(ct);
        try
        {
            using var state = new WorkbenchStore(Root);
            var window = state.Window(id);
            if (state.DedicatedReader(id))
                throw new WorkbenchError("专用审阅会话不能交接新建会话", WorkbenchFailure.Forbidden);
            if (state.Topic(window.TopicId).Status != "active")
                throw new WorkbenchError("已归档小组不能交接新建会话", WorkbenchFailure.Conflict);
            if (state.SessionContinuations().Any(job => job.Window == window.Id))
                throw new WorkbenchError("当前会话正在交接中，请等待完成", WorkbenchFailure.Conflict);
            using var engine = Engine.Create(window.Engine, window.Project);
            if (!engine.Capabilities.Allows("new"))
                throw new WorkbenchError("当前引擎不支持新建会话");
            if (summary != null)
            {
                string continuationId = state.ScheduleManualContinuation(window.Id, summary, title);
                events.Changed();
                return new { mode = "manual", continuationId, status = "queued" };
            }
            if (!terminals.TryGetValue(window.Id, out var terminal) || !terminal.Online)
                throw new WorkbenchError("终端离线，请先启动 Agent 后再发起交接", WorkbenchFailure.Conflict);
            bool autoSwitch = engine.CreatesSessionBeforeLaunch && window.Session != null && engine.Capabilities.Allows("resume");
            if (autoSwitch && state.HasPendingHandoffRequest(window.Id))
                throw new WorkbenchError("已通知 Agent 整理交接，请等待响应；若旧会话已卡死，可展开「手动填写摘要直接交接」", WorkbenchFailure.Conflict);
            if (autoSwitch) state.MarkHandoffRequested(window.Id);
            string messageId = Guid.NewGuid().ToString("N");
            try
            {
                state.PostPaneMessage(window.Id, messageId, BuildHandoffPrompt(autoSwitch, note), []);
            }
            catch
            {
                if (autoSwitch) state.ClearHandoffRequest(window.Id);
                throw;
            }
            events.Changed();
            return new { mode = autoSwitch ? "auto" : "prompt", messageId, status = "requested" };
        }
        finally { lifecycle.Release(); }
    }

    private static string BuildHandoffPrompt(bool autoSwitch, string? note)
    {
        string extra = note == null ? "" : $"\n用户补充交接重点：{note}\n";
        if (autoSwitch)
            return "【交接并创建新会话】用户请求整理当前对话并开启新会话。" + extra +
                "请按以下步骤完成交接（不要等待额外确认）：\n" +
                "1. 若当前上下文允许且有必要，先尝试原生压缩；\n" +
                "2. 将当前目标、已完成进展、关键改动/文件、未完成待办、待回复 MSG_ID 写入个人知识库检查点（kb-create-record，scope=agent）；\n" +
                "3. 为新会话拟定简洁标题（概括当前要继续的任务，末尾必须带 `-使用中`，例如：`模块名-待办摘要-使用中`）；\n" +
                "4. 调用 `continue_session`（`nativeCompaction` 填 `compacted` / `failed` / `unavailable` 之一，`usagePercent` 填实际占用，不确定时可省略），传入 `title`、`summary` 和 `knowledgePath`。\n" +
                "平台收到后会在你本轮空闲时自动备份并开启新会话、投递交接文档，并将原会话标题改为 `-已归档` 后归档。";
        return "【交接并创建新会话】用户请求整理当前对话并准备切换到新会话。" + extra +
            "当前引擎暂不支持平台在启动前预分配会话编号，请按以下步骤完成：\n" +
            "1. 将当前目标、已完成进展、关键改动/文件、未完成待办、待回复 MSG_ID 写入个人知识库检查点（kb-create-record，scope=agent）；\n" +
            "2. 为新会话拟定简洁标题（概括当前要继续的任务，末尾必须带 `-使用中`，例如：`模块名-待办摘要-使用中`）；\n" +
            "3. 若当前会话具备原生会话管理接口，请将原会话标题末尾改为 `-已归档` 并设为归档，并在回复中给出交接摘要、推荐新标题及知识库记录路径。";
    }

    private async Task<bool> TryRenameHistory(Engine engine, string sessionId, string title, CancellationToken ct)
    {
        if (!engine.SupportsNativeRename) return true;
        try
        {
            await engine.RenameSession(sessionId, title, ct);
            return true;
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is not OutOfMemoryException)
        {
            logger.LogWarning("Could not rename session {Session}: {Type}", sessionId, error.GetType().Name);
            return false;
        }
    }

    internal async Task ForceContinuation(string id, CancellationToken ct)
    {
        await lifecycle.WaitAsync(ct);
        try
        {
            using var state = new WorkbenchStore(Root);
            var window = state.Window(id);
            var job = state.SessionContinuations().FirstOrDefault(item => item.Window == id)
                ?? throw new WorkbenchError("当前没有等待中的会话接续", WorkbenchFailure.Conflict);
            if (job.Stage != "queued")
                throw new WorkbenchError("会话接续已开始执行，无法重复触发", WorkbenchFailure.Conflict);
            if (window.Engine != job.Engine || window.Session != job.OldSession)
            {
                state.FinishContinuation(job, false);
                events.Changed();
                throw new WorkbenchError("当前会话已变化，原接续任务已取消", WorkbenchFailure.Conflict);
            }
            if (!terminals.TryGetValue(window.Id, out var terminal) || !terminal.Online)
                throw new WorkbenchError("终端离线，请先启动 Agent 再立即接续", WorkbenchFailure.Conflict);
            await ExecuteQueuedContinuation(state, job, window, force: true, ct);
        }
        finally { lifecycle.Release(); }
    }

    internal async Task CancelContinuation(string id, CancellationToken ct)
    {
        await lifecycle.WaitAsync(ct);
        try
        {
            using var state = new WorkbenchStore(Root);
            state.Window(id);
            if (!state.CancelContinuation(id))
                throw new WorkbenchError("当前没有进行中的会话接续", WorkbenchFailure.Conflict);
            events.Changed();
        }
        finally { lifecycle.Release(); }
    }

    private async Task ExecuteQueuedContinuation(WorkbenchStore state, SessionContinuation job, AgentWindow window, bool force, CancellationToken ct)
    {
        backingUpSessions.TryAdd(window.Id, 0);
        events.RefreshPages();
        try { await BackupContinuation(job, window, ct); }
        finally { backingUpSessions.TryRemove(window.Id, out _); }
        await Open(state, window with { Session = null, SessionTitle = job.Title }, ct,
            restartingForSettings: true, continuation: job, forceContinuation: force);
        events.Changed();
    }

    private readonly ConcurrentDictionary<string,byte> backingUpSessions=new();

    private async Task ContinueSessions(WorkbenchStore state,CancellationToken ct)
    {
        foreach (var job in state.SessionContinuations())
        {
            await lifecycle.WaitAsync(ct);
            try
            {
                var window=state.Window(job.Window);
                if (window.Engine!=job.Engine || window.Session!=(job.Stage=="queued"?job.OldSession:job.NewSession))
                {
                    if (job.Stage=="starting" && window.Engine==job.Engine && window.Session==job.OldSession)
                        state.ResetContinuation(job);
                    else state.FinishContinuation(job,false);
                    continue;
                }
                terminals.TryGetValue(window.Id,out var terminal);
                switch (job.Stage)
                {
                    case "queued":
                        if (terminal?.CanDeliver(true)!=true || terminal.ViewState().Activity!="idle" || state.HasUnsettledDelivery(window.Id)) break;
                        await ExecuteQueuedContinuation(state,job,window,force:false,ct);
                        break;
                    case "starting":
                        if (terminal?.CanDeliver(true)==true && terminal.ViewState().Activity=="idle")
                        {
                            state.ReleaseContinuation(job,window);
                            events.Changed();
                        }
                        else if (terminal!=null && !terminal.Online ||
                            terminal?.HasKeyboardInput!=true && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - job.StartedAt >= 120)
                        {
                            await RestorePreviousSession(state,job,window,ct);
                        }
                        break;
                    case "handoff":
                        var delivery=state.ContinuationDelivery(job);
                        if (delivery=="delivered")
                        {
                            if (state.Windows().Any(other=>other.Engine==job.Engine && other.Session==job.OldSession)) break;
                            using var engine=Engine.Create(job.Engine,window.Project);
                            if (engine.Capabilities.NativeArchive)
                            {
                                using var timeout=SessionCatalog.Deadline(ct);
                                string archivedTitle=SessionTitles.WithStatus(job.OldTitle ?? job.Title,active:false,fallback:job.OldSession);
                                bool renamed=await TryRenameHistory(engine,job.OldSession,archivedTitle,timeout.Token);
                                await engine.ChangeHistory(job.OldSession,"archive",timeout.Token);
                                if (!renamed)
                                    state.RecordHandoffWarning(window,$"已归档原会话「{job.OldTitle ?? job.OldSession}」，但原生客户端未接受将标题改为「{archivedTitle}」，请到原生客户端手动核对。");
                            }
                            else state.SetArchive(job.Engine,job.OldSession,true);
                            state.FinishContinuation(job,true);
                            events.Changed();
                        }
                        else if (delivery=="ignored") state.FinishContinuation(job,false);
                        break;
                }
            }
            catch (WorkbenchError error) when (job.Stage=="queued" && error.Failure==WorkbenchFailure.Conflict)
            {
                // A simultaneous terminal edit or receipt can safely postpone this switch.
            }
            catch (Exception error) when (!ct.IsCancellationRequested && error is not OutOfMemoryException)
            {
                logger.LogWarning("Session continuation {Id} paused: {Type}",job.Id,error.GetType().Name);
                if (job.Stage=="queued")
                {
                    state.FinishContinuation(job,false);
                    var previous=state.Window(job.Window);
                    if (previous.Session==job.OldSession && (!terminals.TryGetValue(job.Window,out var terminal) || !terminal.Online))
                    {
                        try { await Open(state,previous,ct,reopening:true); }
                        catch (Exception failure) when (!ct.IsCancellationRequested)
                        { logger.LogWarning("Could not reopen previous session for {Id}: {Type}",job.Id,failure.GetType().Name); }
                    }
                    events.Changed();
                }
            }
            finally { lifecycle.Release(); }
        }
    }

    private async Task RestorePreviousSession(WorkbenchStore state,SessionContinuation job,AgentWindow window,CancellationToken ct)
    {
        var previous=window with {Session=job.OldSession,SessionTitle=job.OldTitle};
        // An unready candidate has not been issued any handoff. Keep its history and return to the previous binding.
        if (terminals.TryGetValue(window.Id,out var candidate) && candidate.Online)
        {
            await candidate.CloseForSettingsChange(() =>
            {
                if (candidate.HasKeyboardInput)
                    throw new WorkbenchError("新会话已有用户输入，等待用户处理",WorkbenchFailure.Conflict);
                state.Offline(window.Id);
            },false,ct);
        }
        state.FinishContinuation(job,false);
        await DisposeTerminal(window.Id);
        state.RestoreSession(previous);
        await Open(state,previous,ct,reopening:true);
        events.Changed();
    }

    private async Task BackupContinuation(SessionContinuation job,AgentWindow window,CancellationToken ct)
    {
        string directory=Path.Combine(Root,"session-backups",window.Id);
        StorageDirectories.CreatePrivateDirectory(directory);
        using var guard=WorkspaceDirectoryGuard.Open(directory);
        string path=Path.Combine(directory,job.Id+".json");
        if (File.Exists(path))
        {
            using var existing=guard.Read(path);
            return;
        }
        System.Text.Json.Nodes.JsonNode? history=null;
        if (window.Engine=="codex")
        {
            using var codex=new CodexEngine(window.Project);
            using var timeout=SessionCatalog.Deadline(ct);
            history=await codex.ExportThread(job.OldSession,timeout.Token);
        }
        string temporary=path+".writing";
        guard.Delete(temporary);
        try
        {
            await using (var output=guard.Create(temporary))
                await JsonSerializer.SerializeAsync(output,new {job.OldSession,job.OldTitle,job.Engine,job.Summary,job.KnowledgePath,history},cancellationToken:ct);
            guard.Publish(temporary,path,replace:false);
        }
        finally { guard.Delete(temporary); }
    }
}
