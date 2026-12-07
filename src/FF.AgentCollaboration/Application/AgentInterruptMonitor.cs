using System.Text.RegularExpressions;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;
using FF.AgentCollaboration.Infrastructure.Terminal;
using FF.AgentCollaboration.Shared;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace FF.AgentCollaboration.Application;

internal sealed class AgentInterruptMonitor(WorkbenchStartup startup,WorkbenchEvents events,NotificationService notices,
    ILogger<AgentInterruptMonitor> logger,TimeProvider clock)
{
    private sealed record NativeWatch(string Generation,long WorkStarted,long? IdleSince=null,IReadOnlySet<string>? Tasks=null);
    private sealed class ApprovalWatch(string generation)
    {
        internal string Generation { get; }=generation;
        internal string? Pending;
        internal long Since;
        internal readonly HashSet<string> Notified=[];
    }
    private readonly Dictionary<string,NativeWatch> native=[];
    private readonly Dictionary<string,ApprovalWatch> approvals=[];
    private static readonly TimeSpan IdleGrace=TimeSpan.FromSeconds(18);
    private static readonly TimeSpan ApprovalGrace=TimeSpan.FromSeconds(25);
    private static readonly TimeSpan RetryBackoff=TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryIdleWindow=TimeSpan.FromSeconds(30);
    private static readonly Regex DiagnosticLine=new(
        @"\b(?:error|failed|failure|exception|quota|limit|aborted|disconnected|timeout|HTTP [45]\d\d)\b|错误|失败|异常|额度|中断|断开|超时",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    private static readonly Regex CredentialFragment=new(
        @"\b(?:sk-|ghp_|github_pat_|xox[baprs]-)[\w-]{12,}|\beyJ[\w-]+\.[\w-]+\.[\w-]+|(?<=://)[^\s/@:]+:[^\s/@]+(?=@)",
        RegexOptions.CultureInvariant|RegexOptions.IgnoreCase);

    internal void PlatformBatch(string window,TerminalSession terminal,PlatformTranscriptBatch batch,Func<string,bool> online)
    {
        var failure=batch.Entries.Where(turn=>turn.Kind=="turn" && !turn.InProgress && !string.IsNullOrWhiteSpace(turn.Error))
            .MaxBy(turn=>turn.Id);
        if (failure==null) return;
        lock (terminal.Transcript)
        {
            if (failure.Id<=terminal.LastMonitoredFailure) return;
            terminal.LastMonitoredFailure=failure.Id;
        }
        if (!terminal.Online || terminal.GrantHash is not { } grantHash || terminal.PlatformStatus?.PendingApproval!=null) return;
        var retry=new PlatformInterrupt(grantHash,failure.Input?.ShortId,(clock.GetUtcNow()+RetryBackoff).ToUnixTimeMilliseconds());
        Publish(window,"平台终端本轮失败",Sanitize(failure.Error!),online,failure:retry);
    }

    internal void TerminalExited(string window,TerminalSession terminal,string? session,Func<string,bool> online)
    {
        bool platform=terminal.ControlName!=null;
        if (platform ? !terminal.PlatformReady || terminal.PlatformStatus?.PendingApproval!=null : terminal.NativeApprovalVisible)
            return;
        string kind=platform ? "平台终端" : "原生终端";
        string? run=platform ? $"{terminal.GrantHash}:{session}" : null;
        Publish(window,$"{kind}意外退出（退出码 {terminal.ExitCode?.ToString()??"未知"}）",Tail(terminal.DiagnosticTail()),online,run:run);
    }

    internal void ObserveTerminals(IReadOnlyDictionary<string,TerminalSession> terminals,Func<string,bool> online)
    {
        var live=new HashSet<string>();
        foreach (var (window,terminal) in terminals)
        {
            ObserveNativeState(window,terminal.Generation,terminal.NativeObservedActivity,terminal.DiagnosticTail,online);
            if (!terminal.Online) continue;
            live.Add(window);
            string? approval=terminal.PlatformStatus?.PendingApproval?.Id;
            ObserveApprovalState(window,terminal.Generation,approval,terminal.ControlName==null && terminal.NativeApprovalVisible);
        }
        foreach (string window in native.Keys.Where(key=>!live.Contains(key)).ToArray()) native.Remove(window);
        foreach (string window in approvals.Keys.Where(key=>!live.Contains(key)).ToArray()) approvals.Remove(window);
        DispatchRetries(terminals);
    }

    internal void ObserveApprovalState(string window,string generation,string? platformId,bool nativeWaiting)
    {
        var watch=approvals.GetValueOrDefault(window);
        if (watch?.Generation!=generation)
        {
            approvals.Remove(window);
            watch=null;
        }
        if (platformId==null && !nativeWaiting)
        {
            if (watch!=null) watch.Pending=null;
            return;
        }

        if (watch==null) approvals[window]=watch=new(generation);
        string key=platformId ?? watch.Pending ?? Guid.NewGuid().ToString("N");
        if (watch.Pending!=key)
        {
            watch.Pending=key;
            watch.Since=clock.GetTimestamp();
        }
        if (watch.Notified.Contains(key) || clock.GetElapsedTime(watch.Since)<ApprovalGrace || events.HasUnlockedPage) return;

        try
        {
            using var db=new WorkbenchStore(startup.Root);
            var agent=db.Window(window);
            if (agent.Online && db.Topic(agent.TopicId).Status=="active" && notices.QueueBlocked(agent.TopicId,
                $"approval:{window}:{key}", $"@{agent.Name} 正在等待人工审批。请打开工作台查看该窗格。", "工作台 Agent 待介入"))
                watch.Notified.Add(key);
        }
        catch (Exception error) when (error is SqliteException or WorkbenchError or IOException)
        {
            logger.LogWarning("Unable to queue approval notice for {Window}: {ErrorType}",window,error.GetType().Name);
        }
    }

    internal void DispatchRetries(IReadOnlyDictionary<string,TerminalSession> terminals)
    {
        try
        {
            using var db=new WorkbenchStore(startup.Root);
            long now=clock.GetUtcNow().ToUnixTimeMilliseconds();
            var queued=new HashSet<string>();
            foreach (var retry in db.DueInterruptRetries(now))
            {
                if (queued.Contains(retry.Window)) continue;
                var terminal=terminals.GetValueOrDefault(retry.Window);
                bool sameRun=terminal is {Online:true,ControlName:not null,GrantHash:not null} && terminal.GrantHash==retry.GrantHash;
                bool idle=sameRun && terminal!.ProtocolActivity=="idle" && terminal.PlatformStatus is {Phase:null,PendingApproval:null} &&
                    !terminal.Transcript.HasInProgress && events.WindowActivity.View(retry.Window,
                        new(true,"idle",null,terminal.GrantHash,terminal.LastViewActivity),default).Activity=="idle";
                if (sameRun && !idle && now-retry.Due<RetryIdleWindow.TotalMilliseconds) continue;
                if (db.DispatchInterruptRetry(retry,idle)) queued.Add(retry.Window);
            }
            if (queued.Count>0) events.Changed();
        }
        catch (Exception error) when (error is SqliteException or WorkbenchError or IOException)
        {
            logger.LogWarning("Unable to dispatch Agent interrupt retry: {ErrorType}",error.GetType().Name);
        }
    }

    internal void ObserveNativeState(string window,string generation,Func<string?> activity,Func<string> tail,Func<string,bool> online)
    {
        var watch=native.GetValueOrDefault(window);
        if (watch?.Generation!=generation) watch=null;
        switch (activity())
        {
            case "working":
                native[window]=watch is {IdleSince:null} ? watch : new(generation,clock.GetUtcNow().ToUnixTimeMilliseconds());
                break;
            case "idle" when watch!=null:
                long now=clock.GetTimestamp();
                if (watch.IdleSince is not long since)
                {
                    var tasks=PendingAtIdle(window,watch.WorkStarted);
                    if (tasks.Count>0) native[window]=watch with {IdleSince=now,Tasks=tasks};
                    else native.Remove(window);
                }
                else if (clock.GetElapsedTime(since,now)>=IdleGrace)
                {
                    native.Remove(window);
                    if (activity()=="idle")
                        Publish(window,"原生终端已待命，仍有任务未结案",Tail(tail()),online,watch.WorkStarted,watch.Tasks);
                }
                break;
            case null when watch!=null:
                native[window]=watch with {IdleSince=null};
                break;
            default:
                native.Remove(window);
                break;
        }
    }

    private HashSet<string> PendingAtIdle(string window,long workStarted)
    {
        try
        {
            using var db=new WorkbenchStore(startup.Root);
            return db.InterruptTasks(window,workStarted).ToHashSet(StringComparer.Ordinal);
        }
        catch (SqliteException error)
        {
            logger.LogWarning("Unable to read working tasks for {Window}: {ErrorType}",window,error.GetType().Name);
            return [];
        }
    }

    private void Publish(string window,string reason,string summary,Func<string,bool> online,long? workStarted=null,
        IReadOnlySet<string>? observedTasks=null,string? run=null,PlatformInterrupt? failure=null)
    {
        try
        {
            using var db=new WorkbenchStore(startup.Root);
            if (db.RecordInterrupt(window,reason,summary,online,workStarted,observedTasks,run,failure) is not { } alert) return;
            events.Changed();
            if (alert.UserNotice!=null) notices.QueueBlocked(alert.Topic,alert.Post,alert.UserNotice);
        }
        catch (Exception error) when (error is SqliteException or WorkbenchError or IOException)
        {
            logger.LogWarning("Unable to record Agent interrupt for {Window}: {ErrorType}",window,error.GetType().Name);
        }
    }

    private static string Tail(string text)
    {
        string plain=DiagnosticText.EngineMessage(text.ReplaceLineEndings("\n"));
        string detail=string.Join('\n',plain.Split('\n',StringSplitOptions.TrimEntries).Where(line=>DiagnosticLine.IsMatch(line)).TakeLast(4));
        return FormatSummary(detail);
    }

    private static string Sanitize(string text) =>
        FormatSummary(DiagnosticText.EngineMessage(text.ReplaceLineEndings("\n")));

    private static string FormatSummary(string text)
    {
        string clean=ConfirmationExecution.Redact(CredentialFragment.Replace(text,"[已隐藏]")).Trim();
        return clean.Length>600 ? clean[..600] : clean;
    }
}
