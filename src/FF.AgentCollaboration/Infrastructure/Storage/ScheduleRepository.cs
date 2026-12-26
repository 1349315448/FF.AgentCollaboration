using System.Text.Json;
using FF.AgentCollaboration.Domain;
using Microsoft.Data.Sqlite;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class ScheduleRepository(StoreSession db)
{
    private const string ScheduleColumns="id,topic,target,name,message,rule,status,next_run_utc,run_count,last_run_utc,last_message,last_outcome";

    private static ScheduledTask ReadSchedule(SqliteDataReader row) => new(
        row.GetString(0),row.GetString(1),row.GetString(2),row.GetString(3),row.GetString(4),
        JsonSerializer.Deserialize<ScheduleRule>(row.GetString(5))!,row.GetString(6),
        row.IsDBNull(7) ? null : row.GetInt64(7),row.GetInt32(8),
        row.IsDBNull(9) ? null : row.GetInt64(9),Optional(row,10),Optional(row,11));

    internal AgentWindow? ScheduleTarget(string topic,string target)
    {
        var window=db.Read($"SELECT {WindowRepository.AgentColumns} FROM windows WHERE id=$p0 AND topic_id=$p1 AND closed=0",
            WindowRepository.Agent,target,topic).SingleOrDefault();
        return window!=null && !new PeerAccessRepository(db).DedicatedReader(target) ? window : null;
    }

    internal ScheduledTask[] Schedules(string topic)
    {
        _=new TopicRepository(db).Topic(topic);
        return db.Read($"SELECT {ScheduleColumns} FROM scheduled_tasks WHERE topic=$p0 ORDER BY rowid",ReadSchedule,topic).ToArray();
    }

    internal Dictionary<string,int> ScheduleCounts() => db.Read("""
        SELECT topic,count(*) FROM scheduled_tasks WHERE status='enabled' GROUP BY topic
        """,row=>(Topic:row.GetString(0),Count:row.GetInt32(1))).ToDictionary(row=>row.Topic,row=>row.Count);

    internal string[] DueSchedules(long now) => db.Read("""
        SELECT id FROM scheduled_tasks WHERE status='enabled' AND next_run_utc<=$p0
        ORDER BY next_run_utc,rowid LIMIT 128
        """,row=>row.GetString(0),now).ToArray();

    internal ScheduledTask? FindSchedule(string id) =>
        db.Read($"SELECT {ScheduleColumns} FROM scheduled_tasks WHERE id=$p0",ReadSchedule,id).SingleOrDefault();

    internal ScheduledTask RequireSchedule(string topic,string id) =>
        FindSchedule(id) is { } task && task.Topic==topic ? task :
            throw new WorkbenchError("当前小组没有此定时任务",WorkbenchFailure.NotFound);

    internal void RequireActiveScheduleTopic(string topic)
    {
        if (new TopicRepository(db).Topic(topic).Status!="active")
            throw new WorkbenchError("当前小组已归档",WorkbenchFailure.Conflict);
    }

    internal void StopTopicSchedules(string topic) => db.Exec("""
        UPDATE scheduled_tasks SET status='paused',last_outcome='stopped_archived'
        WHERE topic=$p0 AND status='enabled'
        """,topic);

    internal void SetScheduleEnabled(string topic,string id,bool enabled,long now,TimeZoneInfo zone)
    {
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
        db.Exec("UPDATE scheduled_tasks SET status=$p1,next_run_utc=$p2 WHERE id=$p0",id,status,next);
    }

    internal void DeleteSchedule(string topic,string id)
    {
        _=RequireSchedule(topic,id);
        db.Exec("DELETE FROM scheduled_tasks WHERE id=$p0",id);
    }

    internal string? SkipScheduleRun(ScheduledTask task,AgentWindow target,long now,TimeZoneInfo zone,Func<string,bool> online)
    {
        if (!task.Rule.InWindow(now,zone)) return "skipped_window";
        if (!online(target.Id) && !(target.AutoReceive && new IdleSleepRepository(db).IsAutoSleeping(target.Id))) return "skipped_offline";
        if (task.LastRunUtc is { } last && now-last<ScheduleRule.MinimumInterval) return "skipped_interval";
        if (task.LastMessage!=null && db.Read("""
            SELECT 1 FROM inbox WHERE id=$p0 AND acknowledged=0
            AND state NOT IN ('cancelled','failed') AND work_state NOT IN ('completed','replied')
            """,row=>row.GetInt32(0),task.LastMessage).Count!=0) return "skipped_busy";
        return null;
    }

    internal void SaveScheduleRun(ScheduledTask task,string outcome,string? message,long now,TimeZoneInfo zone,bool manual)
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
        db.Exec("""
            UPDATE scheduled_tasks SET status=$p1,next_run_utc=$p2,run_count=$p3,last_run_utc=$p4,
                last_message=coalesce($p5,last_message),last_outcome=$p6 WHERE id=$p0
            """,task.Id,status,next,runs,last,message,outcome);
    }
}
