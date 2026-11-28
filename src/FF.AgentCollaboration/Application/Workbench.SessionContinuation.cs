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
                        backingUpSessions.TryAdd(window.Id,0);
                        events.RefreshPages();
                        try { await BackupContinuation(job,window,ct); }
                        finally { backingUpSessions.TryRemove(window.Id,out _); }
                        await Open(state,window with { Session=null,SessionTitle=job.Title },ct,restartingForSettings:true,continuation:job);
                        events.Changed();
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
                                await engine.ChangeHistory(job.OldSession,"archive",timeout.Token);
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
