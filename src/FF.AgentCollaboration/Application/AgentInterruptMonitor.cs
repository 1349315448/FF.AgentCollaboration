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
    private readonly Dictionary<string,NativeWatch> native=[];
    private static readonly TimeSpan IdleGrace=TimeSpan.FromSeconds(18);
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
        if (!terminal.Online || terminal.PlatformStatus?.PendingApproval!=null) return;
        Publish(window,"平台终端本轮失败",Sanitize(failure.Error!),online);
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

    internal void ObserveNative(IEnumerable<KeyValuePair<string,TerminalSession>> terminals,Func<string,bool> online)
    {
        var current=terminals.ToArray();
        foreach (var (window,terminal) in current)
            ObserveNativeState(window,terminal.Generation,terminal.NativeObservedActivity,terminal.DiagnosticTail,online);
        var live=current.Select(pair=>pair.Key).ToHashSet();
        foreach (string window in native.Keys.Where(key=>!live.Contains(key)).ToArray()) native.Remove(window);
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

    private void Publish(string window,string reason,string summary,Func<string,bool> online,long? workStarted=null,IReadOnlySet<string>? observedTasks=null,string? run=null)
    {
        try
        {
            using var db=new WorkbenchStore(startup.Root);
            if (db.RecordInterrupt(window,reason,summary,online,workStarted,observedTasks,run) is not { } alert) return;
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
