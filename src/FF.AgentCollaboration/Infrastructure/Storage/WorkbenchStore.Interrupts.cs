using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed record PlatformInterrupt(string GrantHash,string? Reference,long RetryAt);
internal sealed record InterruptRetry(string Task,string Window,string? GrantHash,long Due);

internal sealed partial class WorkbenchStore
{
    private void InitializeInterrupts()
    {
        Exec("""
            CREATE TABLE IF NOT EXISTS agent_interrupt(
                task TEXT PRIMARY KEY REFERENCES inbox(id) ON DELETE CASCADE,
                last_reply INTEGER, alerted INTEGER NOT NULL DEFAULT 0,
                auto_retried INTEGER NOT NULL DEFAULT 0, retry_due INTEGER, retry_run TEXT, retry_message TEXT
            );
            """);
        var columns=Read("PRAGMA table_info(agent_interrupt)",row=>row.GetString(1));
        if (!columns.Contains("auto_retried")) Exec("ALTER TABLE agent_interrupt ADD COLUMN auto_retried INTEGER NOT NULL DEFAULT 0");
        if (!columns.Contains("retry_due")) Exec("ALTER TABLE agent_interrupt ADD COLUMN retry_due INTEGER");
        if (!columns.Contains("retry_run")) Exec("ALTER TABLE agent_interrupt ADD COLUMN retry_run TEXT");
        if (!columns.Contains("retry_message")) Exec("ALTER TABLE agent_interrupt ADD COLUMN retry_message TEXT");
        Exec("""
            CREATE INDEX IF NOT EXISTS agent_interrupt_due ON agent_interrupt(retry_due) WHERE retry_due IS NOT NULL;
            CREATE UNIQUE INDEX IF NOT EXISTS agent_interrupt_message ON agent_interrupt(retry_message) WHERE retry_message IS NOT NULL;
            """);
    }

    private void NoteInterruptReply(string task) => Exec("""
        INSERT INTO agent_interrupt(task,last_reply) VALUES($p0,$p1)
        ON CONFLICT(task) DO UPDATE SET last_reply=excluded.last_reply
        """,task,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    private const string OpenInterruptTask = """
        i.state='delivered' AND i.acknowledged=0 AND i.work_state NOT IN ('completed','replied')
        AND i.source NOT IN ('workbench-confirmation','workbench-restart','workbench-interrupt-retry')
        AND coalesce(a.alerted,0)=0
        """;

    internal List<string> InterruptTasks(string window,long? workStarted,string? run=null,string? original=null,bool exited=false) => Read($"""
        SELECT i.id FROM inbox i LEFT JOIN agent_interrupt a ON a.task=i.id
        WHERE i.target=$p0 AND {OpenInterruptTask}
          AND ($p1 IS NULL OR a.last_reply IS NULL OR a.last_reply<$p1)
          AND (i.id=$p3 OR i.work_state='working' AND ($p2 IS NULL OR i.working_run=$p2)
               OR $p4 AND $p2 IS NOT NULL AND a.retry_run=$p2)
        ORDER BY i.rowid
        """,row=>row.GetString(0),window,workStarted,run,original,exited);

    private string? InterruptOriginal(string window,string? reference)
    {
        if (reference==null || reference.Length is not (8 or 32) || !reference.All(char.IsAsciiHexDigit)) return null;
        var matches=Read("""
            SELECT coalesce(a.task,i.id) FROM inbox i LEFT JOIN agent_interrupt a ON a.retry_message=i.id
            WHERE i.target=$p0 AND i.id GLOB $p1 LIMIT 2
            """,row=>row.GetString(0),window,reference.ToLowerInvariant()+(reference.Length==8?"*":""));
        return matches.Count==1 ? matches[0] : null;
    }

    private bool HasInterruptConfirmation(string window) => Read("""
        SELECT 1 FROM user_confirmations WHERE requester=$p0 AND status IN ('pending','running') LIMIT 1
        """,_=>true,window).Count>0;

    private string? InterruptRun(string window,string grantHash) => Read("""
        SELECT grant_hash||':'||coalesce(session,'') FROM windows
        WHERE id=$p0 AND grant_hash=$p1 AND online=1 AND closed=0
        """,row=>row.GetString(0),window,grantHash).SingleOrDefault();

    internal (string Topic,string Post,string? UserNotice)? RecordInterrupt(string windowId,string reason,string summary,
        Func<string,bool> online,long? workStarted,IReadOnlySet<string>? observedTasks,string? run,PlatformInterrupt? failure=null)
    {
        var created=new List<string>();
        (string Topic,string Post,string? UserNotice)? result=null;
        try
        {
            Atomic(() =>
            {
                var window=Window(windowId);
                var topic=Topic(window.TopicId);
                if (topic.Status!="active" || workStarted.HasValue && !window.Online || HasInterruptConfirmation(windowId)) return;
                if (failure!=null)
                {
                    run=InterruptRun(windowId,failure.GrantHash);
                    if (run==null || !window.PlatformInbox) return;
                }
                var tasks=InterruptTasks(windowId,workStarted,run,InterruptOriginal(windowId,failure?.Reference),exited:failure==null && run!=null);
                if (observedTasks!=null) tasks.RemoveAll(id=>!observedTasks.Contains(id));
                if (failure!=null && window.AutoReceive && !window.DedicatedReadOnly)
                    tasks.RemoveAll(task=>Exec("""
                        INSERT INTO agent_interrupt(task,auto_retried,retry_due,retry_run) VALUES($p0,1,$p1,$p2)
                        ON CONFLICT(task) DO UPDATE SET auto_retried=1,retry_due=excluded.retry_due,retry_run=excluded.retry_run
                        WHERE agent_interrupt.auto_retried=0 AND agent_interrupt.alerted=0
                        """,task,failure.RetryAt,run)==1);
                if (tasks.Count==0) return;
                foreach (string task in tasks)
                    Exec("""
                        INSERT INTO agent_interrupt(task,alerted) VALUES($p0,1)
                        ON CONFLICT(task) DO UPDATE SET alerted=1,retry_due=NULL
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

    internal List<InterruptRetry> DueInterruptRetries(long now) => Read("""
        SELECT a.task,i.target,w.grant_hash,a.retry_due FROM agent_interrupt a
        JOIN inbox i ON i.id=a.task LEFT JOIN windows w ON w.id=i.target
        WHERE a.retry_due<=$p0 ORDER BY a.retry_due,a.task
        """,row=>new InterruptRetry(row.GetString(0),row.GetString(1),Optional(row,2),row.GetInt64(3)),now);

    internal bool DispatchInterruptRetry(InterruptRetry retry,bool idle)
    {
        bool queued=false;
        Atomic(()=>
        {
            if (Exec("UPDATE agent_interrupt SET retry_due=NULL WHERE task=$p0 AND retry_due=$p1",retry.Task,retry.Due)!=1 ||
                !idle || !CanResumeInterrupt(retry.Task)) return;

            var original=Preview(retry.Task);
            string id=Guid.NewGuid().ToString("N");
            string text=$"【工作台自动续办，仅此一次】原 MSG_ID：{original.Id}。请从已完成的步骤继续，先核对是否已有外部操作结果。涉及再次执行外部操作时，请重新发起所需确认。结案沿用原 MSG_ID。\n"+original.AsText();
            Exec("""
                INSERT INTO inbox(id,source,target,sender,text,files,document,state,topic_id,created_at,native_offer,native_offered_at,reply_policy)
                SELECT $p1,$p2,target,'工作台', $p3,'[]',0,'pending',topic_id,CURRENT_TIMESTAMP,'deferred-automatic',unixepoch(),'none'
                FROM inbox WHERE id=$p0
                """,retry.Task,id,InboxItem.InterruptRetrySource,text);
            Exec("UPDATE agent_interrupt SET retry_message=$p1 WHERE task=$p0",retry.Task,id);
            queued=true;
        });
        return queued;
    }

    private bool CanResumeInterrupt(string task)
    {
        string? window=Read($"""
            SELECT i.target FROM agent_interrupt a JOIN inbox i ON i.id=a.task
            JOIN windows w ON w.id=i.target AND w.topic_id=i.topic_id
            JOIN topics t ON t.id=w.topic_id AND t.status='active'
            WHERE a.task=$p0 AND {OpenInterruptTask}
              AND w.online=1 AND w.closed=0 AND w.auto_receive=1
              AND (w.active_terminal_mode='platform' OR w.engine='dsh')
              AND a.retry_run=w.grant_hash||':'||coalesce(w.session,'')
              AND NOT EXISTS(SELECT 1 FROM fed_incoming f JOIN fed_grant g ON g.id=f.grant_id
                             WHERE f.local=i.id AND (g.status<>'approved' OR g.paused=1))
            """,row=>row.GetString(0),task).SingleOrDefault();
        if (window==null || DedicatedReader(window) || HasInterruptConfirmation(window)) return false;
        var item=Preview(task);
        return item.Source!="peer-mailbox" || GroupTerminalAllowed(item);
    }

    private bool CanClaimInterruptRetry(string id) => Read("SELECT task FROM agent_interrupt WHERE retry_message=$p0",
        row=>row.GetString(0),id).SingleOrDefault() is { } task && CanResumeInterrupt(task);
}
