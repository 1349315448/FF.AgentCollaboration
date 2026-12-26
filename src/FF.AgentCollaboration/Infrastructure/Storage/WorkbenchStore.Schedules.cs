using System.Text.Json;
using FF.AgentCollaboration.Domain;
using Microsoft.Data.Sqlite;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializeSchedules() => Exec("""
        CREATE TABLE IF NOT EXISTS scheduled_tasks(
            id TEXT PRIMARY KEY, topic TEXT NOT NULL, target TEXT NOT NULL, name TEXT NOT NULL, message TEXT NOT NULL,
            rule TEXT NOT NULL, status TEXT NOT NULL CHECK(status IN ('enabled','paused','completed')),
            next_run_utc INTEGER, run_count INTEGER NOT NULL DEFAULT 0, last_run_utc INTEGER, last_message TEXT, last_outcome TEXT
        );
        CREATE INDEX IF NOT EXISTS schedules_topic ON scheduled_tasks(topic,status);
        CREATE INDEX IF NOT EXISTS schedules_due ON scheduled_tasks(next_run_utc) WHERE status='enabled';
        """);

    internal AgentWindow? ScheduleTarget(string topic,string target) =>
        ReadSnapshot(() => new ScheduleRepository(Db).ScheduleTarget(topic, target));

    internal ScheduledTask[] Schedules(string topic) =>
        ReadSnapshot(() => new ScheduleRepository(Db).Schedules(topic));

    internal Dictionary<string,int> ScheduleCounts() =>
        ReadSnapshot(() => new ScheduleRepository(Db).ScheduleCounts());

    internal string[] DueSchedules(long now) =>
        ReadSnapshot(() => new ScheduleRepository(Db).DueSchedules(now));

    internal UserConfirmation CompleteScheduleCard(string topic,string id,UserConfirmationDecision decision,
        Func<UserConfirmation,ScheduledTask> create,Action requirePage)
    {
        UserConfirmation finished=default!;
        Atomic(()=>{
            requirePage();
            var card=ClaimConfirmationCore(topic,id);
            if(card.Request.Kind!="schedule_create") throw new WorkbenchError("此卡片不能创建定时任务");
            decision.Resolve(card.Request);
            if (decision.Decision=="reject")
            {
                finished=FinishConfirmationCore(card,"rejected",new("用户已拒绝"));
                return;
            }
            var task=create(card);
            Exec("""
                INSERT INTO scheduled_tasks(id,topic,target,name,message,rule,status,next_run_utc)
                VALUES($p0,$p1,$p2,$p3,$p4,$p5,'enabled',$p6)
                """,task.Id,task.Topic,task.Target,task.Name,task.Message,JsonSerializer.Serialize(task.Rule),task.NextRunUtc);
            finished=FinishConfirmationCore(card,"completed",new("定时任务已创建",Schedule:new(
                task.Id,task.Name,task.Target,task.Rule.Kind,task.NextRunUtc)));
        });
        return finished;
    }

    private ScheduledTask? FindSchedule(string id) =>
        ReadSnapshot(() => new ScheduleRepository(Db).FindSchedule(id));

    private ScheduledTask RequireSchedule(string topic,string id) =>
        ReadSnapshot(() => new ScheduleRepository(Db).RequireSchedule(topic, id));

    private void RequireActiveScheduleTopic(string topic) =>
        ReadSnapshot(() => new ScheduleRepository(Db).RequireActiveScheduleTopic(topic));

    private void StopTopicSchedules(string topic) =>
        Atomic(() => new ScheduleRepository(Db).StopTopicSchedules(topic));

    internal void SetScheduleEnabled(string topic,string id,bool enabled,long now,TimeZoneInfo zone) =>
        Atomic(() => new ScheduleRepository(Db).SetScheduleEnabled(topic, id, enabled, now, zone));

    internal void DeleteSchedule(string topic,string id) =>
        Atomic(() => new ScheduleRepository(Db).DeleteSchedule(topic, id));

    internal string? RunSchedule(string id,string? manualTopic,long now,TimeZoneInfo zone,Func<string,bool> online)
    {
        string? outcome=null;
        var created=new List<string>();
        try
        {
            Atomic(()=>{
                var task=manualTopic==null ? FindSchedule(id) : RequireSchedule(manualTopic,id);
                if (task==null || manualTopic==null && (task.Status!="enabled" || task.NextRunUtc==null || task.NextRunUtc>now)) return;
                if (task.Status=="completed")
                    throw new WorkbenchError("定时任务已完成",WorkbenchFailure.Conflict);

                var topic=Topic(task.Topic,includeDeleted:true);
                if (topic.Status!="active")
                {
                    if (manualTopic!=null) RequireActiveScheduleTopic(topic.Id);
                    StopTopicSchedules(topic.Id);
                    outcome="stopped_archived";
                    return;
                }
                var target=ScheduleTarget(topic.Id,task.Target);
                outcome=target==null ? "stopped_target" : SkipScheduleRun(task,target,now,zone,online);
                string? message=null;
                if (outcome==null)
                {
                    string post=Guid.NewGuid().ToString("N");
                    var origin=new ChatPostRepository.ChatOrigin(InboxItem.ScheduleSource,"工作台 · 定时任务",topic.Id,topic.Project);
                    SaveChat(post,origin,$"@{target!.Name} {task.Message}",[]);
                    const string instructions="定时任务。执行完毕用 report_task_status 标记 completed。如需回传结果，可关联本条 MSG_ID 向 @工作台用户 发最终回信。";
                    message=DeliverLocalChat(post,origin,target,task.Message+"\n\n"+instructions,[],null,created,replyPolicy:"none");
                    outcome="queued";
                }
                SaveScheduleRun(task,outcome,message,now,zone,manualTopic!=null);
            });
        }
        catch
        {
            foreach (string path in created) File.Delete(path);
            throw;
        }
        return outcome;
    }

    private string? SkipScheduleRun(ScheduledTask task,AgentWindow target,long now,TimeZoneInfo zone,Func<string,bool> online) =>
        ReadSnapshot(() => new ScheduleRepository(Db).SkipScheduleRun(task, target, now, zone, online));

    private void SaveScheduleRun(ScheduledTask task,string outcome,string? message,long now,TimeZoneInfo zone,bool manual) =>
        Atomic(() => new ScheduleRepository(Db).SaveScheduleRun(task, outcome, message, now, zone, manual));
}
