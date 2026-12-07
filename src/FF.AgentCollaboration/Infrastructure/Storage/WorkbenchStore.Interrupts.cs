using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializeInterrupts() => Exec("""
        CREATE TABLE IF NOT EXISTS agent_interrupt(
            task TEXT PRIMARY KEY REFERENCES inbox(id) ON DELETE CASCADE,
            last_reply INTEGER, alerted INTEGER NOT NULL DEFAULT 0
        );
        """);

    private void NoteInterruptReply(string task) => Exec("""
        INSERT INTO agent_interrupt(task,last_reply) VALUES($p0,$p1)
        ON CONFLICT(task) DO UPDATE SET last_reply=excluded.last_reply
        """,task,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    internal List<string> InterruptTasks(string window,long? workStarted,string? run=null) => Read("""
        SELECT i.id FROM inbox i LEFT JOIN agent_interrupt a ON a.task=i.id
        WHERE i.target=$p0 AND i.work_state='working' AND i.acknowledged=0 AND i.state='delivered'
          AND coalesce(a.alerted,0)=0 AND ($p1 IS NULL OR a.last_reply IS NULL OR a.last_reply<$p1)
          AND ($p2 IS NULL OR i.working_run=$p2)
        ORDER BY i.rowid
        """,row=>row.GetString(0),window,workStarted,run);

    internal (string Topic,string Post,string? UserNotice)? RecordInterrupt(string windowId,string reason,string summary,
        Func<string,bool> online,long? workStarted,IReadOnlySet<string>? observedTasks,string? run)
    {
        var created=new List<string>();
        (string Topic,string Post,string? UserNotice)? result=null;
        try
        {
            Atomic(() =>
            {
                var window=Window(windowId);
                var topic=Topic(window.TopicId);
                if (topic.Status!="active" || workStarted.HasValue && !window.Online || Read("""
                    SELECT 1 FROM user_confirmations WHERE requester=$p0 AND status IN ('pending','running') LIMIT 1
                    """,_=>true,windowId).Count>0) return;
                var tasks=InterruptTasks(windowId,workStarted,run);
                if (observedTasks!=null) tasks.RemoveAll(id=>!observedTasks.Contains(id));
                if (tasks.Count==0) return;
                foreach (string task in tasks)
                    Exec("""
                        INSERT INTO agent_interrupt(task,alerted) VALUES($p0,1)
                        ON CONFLICT(task) DO UPDATE SET alerted=1
                        """,task);
                string post=Guid.NewGuid().ToString("N");
                string taskList=string.Join("、",tasks.Take(12).Select(task=>task[..8]))+
                    (tasks.Count>12 ? $" 等 {tasks.Count} 项" : "");
                var sender=new ChatOrigin("workbench-system","工作台",topic.Id,topic.Project);
                string title=$"@{window.Name} 异常停工";
                string detail=$"{title} · {reason}\n未结案 MSG_ID：{taskList}"+(summary.Length==0?"":"\n"+summary);
                if (topic.LeaderWindowId is not { } leaderId || leaderId==windowId || !online(leaderId))
                {
                    SaveChat(post,sender,detail,[]);
                    result=(topic.Id,post,detail);
                    return;
                }
                var leader=Window(leaderId);
                SaveChat(post,sender,$"{title} · 已通知组长 @{leader.Name}",[]);
                var delivery=EnqueueLocal(sender,leader,detail,[],null,null,false,null,true,created,replyPolicy:"none");
                LinkChat(delivery.Id,post,topic.Id,leader.Id,leader.Name);
                result=(topic.Id,post,null);
            });
            return result;
        }
        catch
        {
            foreach (string path in created) File.Delete(path);
            throw;
        }
    }
}
