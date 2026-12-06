using System.Globalization;
using System.Text.RegularExpressions;

namespace FF.AgentCollaboration.Domain;

internal sealed record ScheduleRequest(string? Name,string? Target,string? Kind,string? Message,
    int? DelaySeconds=null,string? RunAt=null,int? IntervalSeconds=null,ScheduleWindow? ActiveWindow=null,
    string? Cron=null,int? MaxRuns=null);

internal sealed record ScheduleWindow(string? Start,string? End);
internal sealed record ScheduleCreated(string Id,string Name,string Target,string Kind,long? NextRunUtc);

internal sealed record ScheduledTask(string Id,string Topic,string Target,string Name,string Message,ScheduleRule Rule,
    string Status,long? NextRunUtc,int RunCount,long? LastRunUtc,string? LastMessage,string? LastOutcome);

internal sealed record ScheduleRule(string Kind,long? RunAtUtc,int? IntervalSeconds,ScheduleWindow? ActiveWindow,
    string? Cron,int? MaxRuns)
{
    internal const int MinimumInterval=60;

    internal static ScheduleRule From(ScheduleRequest request,long now,TimeZoneInfo zone)
    {
        if (request.MaxRuns is <= 0) throw new WorkbenchError("最大次数必须大于零");
        if (request.Kind=="once")
        {
            if (request.IntervalSeconds!=null || request.ActiveWindow!=null || request.Cron!=null || request.MaxRuns!=null ||
                (request.DelaySeconds==null)==(request.RunAt==null))
                throw new WorkbenchError("单次任务请填写倒计时或绝对时间，两项选一");
            if (request.DelaySeconds is <=0) throw new WorkbenchError("倒计时必须大于零秒");
            long at=request.DelaySeconds is { } delay ? now+delay : Absolute(request.RunAt);
            if (at<=now) throw new WorkbenchError("单次任务的时间必须晚于当前时间");
            return new("once",at,null,null,null,null);
        }
        if (request.DelaySeconds!=null || request.RunAt!=null)
            throw new WorkbenchError("循环任务无需填写单次触发时间");
        if (request.Kind=="interval")
        {
            if (request.IntervalSeconds is not >= MinimumInterval || request.Cron!=null)
                throw new WorkbenchError("固定间隔至少为 60 秒");
            if (request.ActiveWindow is { } window && Clock(window.Start)==Clock(window.End))
                throw new WorkbenchError("生效时间区间的起止时间不能相同");
            return new("interval",null,request.IntervalSeconds,request.ActiveWindow,null,request.MaxRuns);
        }
        if (request.Kind!="cron" || request.IntervalSeconds!=null || request.ActiveWindow!=null || request.Cron is not { } expression)
            throw new WorkbenchError("请选择单次、固定间隔或五段 Cron");
        if (ScheduleCron.Parse(expression).Next(now,zone)==null)
            throw new WorkbenchError("Cron 在未来八年内无有效触发时间");
        return new("cron",null,null,null,expression.Trim(),request.MaxRuns);
    }

    internal long? Next(long now,TimeZoneInfo zone,long? lastRun=null) => Kind switch
    {
        "once" => Math.Max(now,RunAtUtc!.Value),
        "interval" => NextWindow(now+IntervalSeconds!.Value,zone),
        _ => ScheduleCron.Parse(Cron!).Next(lastRun.HasValue ? Math.Max(now,lastRun.Value+MinimumInterval-1) : now,zone)
    };

    internal bool InWindow(long now,TimeZoneInfo zone)
    {
        if (ActiveWindow is not { } window) return true;
        var time=TimeOnly.FromDateTime(Local(now,zone));
        var start=Clock(window.Start);
        var end=Clock(window.End);
        return start<end ? time>=start && time<end : time>=start || time<end;
    }

    internal long NextWindow(long now,TimeZoneInfo zone)
    {
        if (ActiveWindow is not { } window || InWindow(now,zone)) return now;
        var startTime=Clock(window.Start).ToTimeSpan();
        for (var date=Local(now,zone).Date;;date=date.AddDays(1))
        {
            var start=date+startTime;
            while (zone.IsInvalidTime(start)) start=start.AddMinutes(1);
            var first=Instants(start,zone).Where(at=>at>=now && InWindow(at,zone)).Select(at=>(long?)at).Min();
            if (first!=null) return first.Value;
        }
    }

    internal static DateTime Local(long now,TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(now),zone).DateTime;

    internal static IEnumerable<long> Instants(DateTime local,TimeZoneInfo zone)
    {
        if (zone.IsInvalidTime(local)) yield break;
        if (zone.IsAmbiguousTime(local))
        {
            foreach (var offset in zone.GetAmbiguousTimeOffsets(local))
                yield return new DateTimeOffset(local,offset).ToUnixTimeSeconds();
        }
        else yield return new DateTimeOffset(local,zone.GetUtcOffset(local)).ToUnixTimeSeconds();
    }

    private static TimeOnly Clock(string? value) =>
        TimeOnly.TryParseExact(value,"HH:mm",CultureInfo.InvariantCulture,DateTimeStyles.None,out var time)
            ? time : throw new WorkbenchError("生效时间请填写 HH:mm");

    private static long Absolute(string? value) =>
        value!=null && Regex.IsMatch(value,@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2})?(Z|[+-]\d{2}:\d{2})$") &&
        DateTimeOffset.TryParse(value,CultureInfo.InvariantCulture,DateTimeStyles.None,out var time)
            ? time.ToUnixTimeSeconds() : throw new WorkbenchError("绝对时间请填写带时区的 ISO 8601 时间");
}
