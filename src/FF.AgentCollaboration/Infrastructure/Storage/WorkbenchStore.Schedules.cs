using System.Text.Json;
using FF.AgentCollaboration.Domain;
using Microsoft.Data.Sqlite;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private const string ScheduleColumns="id,topic,target,name,message,rule,status,next_run_utc,run_count,last_run_utc,last_message,last_outcome";

    private void InitializeSchedules() => Exec("""
        CREATE TABLE IF NOT EXISTS scheduled_tasks(
            id TEXT PRIMARY KEY, topic TEXT NOT NULL, target TEXT NOT NULL, name TEXT NOT NULL, message TEXT NOT NULL,
            rule TEXT NOT NULL, status TEXT NOT NULL CHECK(status IN ('enabled','paused','completed')),
            next_run_utc INTEGER, run_count INTEGER NOT NULL DEFAULT 0, last_run_utc INTEGER, last_message TEXT, last_outcome TEXT
        );
        CREATE INDEX IF NOT EXISTS schedules_topic ON scheduled_tasks(topic,status);
        CREATE INDEX IF NOT EXISTS schedules_due ON scheduled_tasks(next_run_utc) WHERE status='enabled';
        """);

    private static ScheduledTask ReadSchedule(SqliteDataReader row) => new(
        row.GetString(0),row.GetString(1),row.GetString(2),row.GetString(3),row.GetString(4),
        JsonSerializer.Deserialize<ScheduleRule>(row.GetString(5))!,row.GetString(6),
        row.IsDBNull(7) ? null : row.GetInt64(7),row.GetInt32(8),
        row.IsDBNull(9) ? null : row.GetInt64(9),Optional(row,10),Optional(row,11));

    internal AgentWindow? ScheduleTarget(string topic,string target)
    {
        var window=Read($"SELECT {AgentColumns} FROM windows WHERE id=$p0 AND topic_id=$p1 AND closed=0",
            Agent,target,topic).SingleOrDefault();
        return window!=null && !DedicatedReader(target) ? window : null;
    }

    internal ScheduledTask[] Schedules(string topic)
    {
        _=Topic(topic);
        return Read($"SELECT {ScheduleColumns} FROM scheduled_tasks WHERE topic=$p0 ORDER BY rowid",ReadSchedule,topic).ToArray();
    }

    internal Dictionary<string,int> ScheduleCounts() => Read("""
        SELECT topic,count(*) FROM scheduled_tasks WHERE status='enabled' GROUP BY topic
        """,row=>(Topic:row.GetString(0),Count:row.GetInt32(1))).ToDictionary(row=>row.Topic,row=>row.Count);

    internal string[] DueSchedules(long now) => Read("""
        SELECT id FROM scheduled_tasks WHERE status='enabled' AND next_run_utc<=$p0
        ORDER BY next_run_utc,rowid LIMIT 128
        """,row=>row.GetString(0),now).ToArray();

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
        Read($"SELECT {ScheduleColumns} FROM scheduled_tasks WHERE id=$p0",ReadSchedule,id).SingleOrDefault();

    private ScheduledTask RequireSchedule(string topic,string id) =>
        FindSchedule(id) is { } task && task.Topic==topic ? task :
            throw new WorkbenchError("当前小组没有此定时任务",WorkbenchFailure.NotFound);

    private void RequireActiveScheduleTopic(string topic)
    {
        if (Topic(topic).Status!="active")
            throw new WorkbenchError("当前小组已归档",WorkbenchFailure.Conflict);
    }

    private void StopTopicSchedules(string topic) => Exec("""
        UPDATE scheduled_tasks SET status='paused',last_outcome='stopped_archived'
        WHERE topic=$p0 AND status='enabled'
        """,topic);

    internal void SetScheduleEnabled(string topic,string id,bool enabled,long now,TimeZoneInfo zone) => Atomic(()=>{
        var task=RequireSchedule(topic,id);
        if (task.Status=="completed") throw new WorkbenchError("定时任务已完成",WorkbenchFailure.Conflict);
        if (enabled)
        {
            RequireActiveScheduleTopic(topic);
            if (ScheduleTarget(topic,task.Target)==null)
                throw new WorkbenchError("目标 Agent 已移除或不能接收定时任务",WorkbenchFailure.Conflict);
        }
        string status=enabled ? "enabled" : "paused";
        if (status==task.Status) return;
        var next=enabled ? task.Rule.Next(now,zone,task.LastRunUtc) : task.NextRunUtc;
        Exec("UPDATE scheduled_tasks SET status=$p1,next_run_utc=$p2 WHERE id=$p0",id,status,next);
    });

    internal void DeleteSchedule(string topic,string id) => Atomic(()=>{
        _=RequireSchedule(topic,id);
        Exec("DELETE FROM scheduled_tasks WHERE id=$p0",id);
    });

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
                    var origin=new ChatOrigin(InboxItem.ScheduleSource,"工作台 · 定时任务",topic.Id,topic.Project);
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

    private string? SkipScheduleRun(ScheduledTask task,AgentWindow target,long now,TimeZoneInfo zone,Func<string,bool> online)
    {
        if (!task.Rule.InWindow(now,zone)) return "skipped_window";
        if (!online(target.Id) && !(target.AutoReceive && IsAutoSleeping(target.Id))) return "skipped_offline";
        if (task.LastRunUtc is { } last && now-last<ScheduleRule.MinimumInterval) return "skipped_interval";
        if (task.LastMessage!=null && Read("""
            SELECT 1 FROM inbox WHERE id=$p0 AND acknowledged=0
            AND state NOT IN ('cancelled','failed') AND work_state NOT IN ('completed','replied')
            """,row=>row.GetInt32(0),task.LastMessage).Count!=0) return "skipped_busy";
        return null;
    }

    private void SaveScheduleRun(ScheduledTask task,string outcome,string? message,long now,TimeZoneInfo zone,bool manual)
    {
        int runs=task.RunCount+(message==null ? 0 : 1);
        long? last=message==null ? task.LastRunUtc : now;
        string status=task.Status;
        long? next=task.NextRunUtc;
        if (outcome=="stopped_target") status="paused";
        else if ((task.Rule.Kind=="once" && (!manual || message!=null)) || runs>=task.Rule.MaxRuns)
        {
            status="completed";
            next=null;
        }
        else if (!manual || message!=null)
        {
            next=outcome=="skipped_window" ? task.Rule.NextWindow(now,zone) : task.Rule.Next(now,zone,last);
            if (next==null) status="completed";
        }
        Exec("""
            UPDATE scheduled_tasks SET status=$p1,next_run_utc=$p2,run_count=$p3,last_run_utc=$p4,
                last_message=coalesce($p5,last_message),last_outcome=$p6 WHERE id=$p0
            """,task.Id,status,next,runs,last,message,outcome);
    }
}
