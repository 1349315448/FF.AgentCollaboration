using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FF.AgentCollaboration.Application;

internal sealed class TaskSchedulerService(WorkbenchStartup startup,Workbench workbench,WorkbenchEvents events,
    ILogger<TaskSchedulerService> logger) : BackgroundService
{
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private static TimeZoneInfo Zone => TimeZoneInfo.Local;

    internal static UserConfirmationRequest Card(WorkbenchStore db,AgentWindow caller,UserConfirmationRequest request)
    {
        var topic=db.Topic(caller.TopicId);
        if (topic.Status!="active") throw new WorkbenchError("请在活动小组申请定时任务",WorkbenchFailure.Conflict);
        var schedule=request.Schedule ?? throw new WorkbenchError("请填写定时任务参数");
        var name=WorkbenchInput.Text(schedule.Name,"任务名称",120);
        if (name.Any(char.IsControl)) throw new WorkbenchError("请填写单行任务名称");
        var text=WorkbenchInput.Text(schedule.Message,"派单正文",6000);
        var target=Target(db,topic.Id,schedule.Target);
        var rule=ScheduleRule.From(schedule,Now,Zone);
        var timing=rule.Kind switch
        {
            "once" when schedule.DelaySeconds is { } delay => $"确认后 {delay} 秒",
            "once" => ScheduleRule.Local(rule.RunAtUtc!.Value,Zone).ToString("yyyy-MM-dd HH:mm:ss"),
            "interval" => $"每 {rule.IntervalSeconds} 秒",
            _ => $"Cron {rule.Cron}"
        };
        var fields=new List<ConfirmationField>{new("任务",name),new("收件 Agent",target.Name),new("触发",timing)};
        if (rule.ActiveWindow is { } window) fields.Add(new("生效时间",$"{window.Start}–{window.End}"));
        if (rule.MaxRuns is { } runs) fields.Add(new("最多派单",$"{runs} 次"));
        if (rule.Kind=="cron" || rule.ActiveWindow!=null || schedule.RunAt!=null) fields.Add(new("工作台时区",Zone.DisplayName));
        return new("schedule_create","创建定时任务","到点会在本组群聊发送以下正文。",text,"确认创建","拒绝",
            Fields:fields.ToArray(),Schedule:schedule with {Name=name,Target=target.Id,Message=text});
    }

    internal static ScheduledTask Create(WorkbenchStore db,UserConfirmation card)
    {
        if (db.ScheduleTarget(card.Topic,card.Requester)==null)
            throw new WorkbenchError("申请窗口已移除或无定时任务权限",WorkbenchFailure.Forbidden);
        var request=card.Request.Schedule!;
        var target=Target(db,card.Topic,request.Target);
        long now=Now;
        var zone=Zone;
        var rule=ScheduleRule.From(request,now,zone);
        return new(card.Id,card.Topic,target.Id,request.Name!,request.Message!,rule,"enabled",rule.Next(now,zone),0,null,null,null);
    }

    internal static object AgentCatalog(WorkbenchStore db,AgentWindow caller)
    {
        if (db.DedicatedReader(caller.Id))
            throw new WorkbenchError("专用审阅终端不能查看定时任务",WorkbenchFailure.Forbidden);
        return db.Schedules(caller.TopicId).Select(task=>new
        {
            task.Id,task.Name,task.Target,task.Rule,task.Status,task.NextRunUtc,task.RunCount,task.LastRunUtc,task.LastOutcome
        }).ToArray();
    }

    internal object Catalog(string topic)
    {
        using var db=new WorkbenchStore(startup.Root);
        var zone=Zone;
        var tasks=db.Schedules(topic);
        var members=db.Windows().Where(window=>window.TopicId==topic).ToDictionary(window=>window.Id,window=>window.Name);
        return new
        {
            timeZone=TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id,out var iana) ? iana : zone.Id,
            tasks=tasks.Select(task=>new {task.Id,task.Target,task.Name,task.Message,task.Rule,task.Status,task.NextRunUtc,
                task.RunCount,task.LastRunUtc,task.LastOutcome,targetName=members.GetValueOrDefault(task.Target)})
        };
    }

    internal void Enable(string topic,string id,bool enabled)
    {
        using var db=new WorkbenchStore(startup.Root);
        db.SetScheduleEnabled(topic,id,enabled,Now,Zone);
        events.Changed();
    }

    internal void Delete(string topic,string id)
    {
        using var db=new WorkbenchStore(startup.Root);
        db.DeleteSchedule(topic,id);
        events.Changed();
    }

    internal string? Trigger(string topic,string id)
    {
        using var db=new WorkbenchStore(startup.Root);
        var outcome=db.RunSchedule(id,topic,Now,Zone,workbench.HasLiveTerminal);
        if (outcome!=null) events.Changed();
        return outcome;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await startup.Ready.WaitAsync(stoppingToken);
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var db=new WorkbenchStore(startup.Root);
                long now=Now;
                var zone=Zone;
                bool changed=false;
                foreach (string id in db.DueSchedules(now))
                {
                    if (stoppingToken.IsCancellationRequested) break;
                    try { changed |= db.RunSchedule(id,null,now,zone,workbench.HasLiveTerminal)!=null; }
                    catch (Exception error)
                    {
                        logger.LogWarning("Scheduled task {Task} could not advance: {ErrorType}",id,error.GetType().Name);
                    }
                }
                if (changed) events.Changed();
            }
            catch (Exception error)
            {
                logger.LogWarning("Scheduled task scan failed: {ErrorType}",error.GetType().Name);
            }
        }
    }

    private static AgentWindow Target(WorkbenchStore db,string topic,string? target) =>
        target!=null && db.ScheduleTarget(topic,WorkbenchInput.Id(target)) is { } window
            ? window : throw new WorkbenchError("定时任务须指定本组可接收任务的 Agent 窗口",WorkbenchFailure.Forbidden);
}
