using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed record InterruptRecovery(string GrantHash,long RetryAt);
internal sealed record InterruptRetry(string Task,string Window,string? GrantHash,long Due);

internal sealed partial class WorkbenchStore
{
    private void InitializeInterrupts()
    {
        if (!Read("PRAGMA table_info(inbox)",row=>row.GetString(1)).Contains("delivered_run"))
            Exec("ALTER TABLE inbox ADD COLUMN delivered_run TEXT");
        if (!Read("PRAGMA table_info(windows)",row=>row.GetString(1)).Contains("interrupt_takeover_at"))
            Exec("ALTER TABLE windows ADD COLUMN interrupt_takeover_at INTEGER NOT NULL DEFAULT 0");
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
        // An interrupted host cannot resume a previous terminal generation.
        CancelInterruptRetries();
    }

    private const string AutoRetrySetting = "auto_retry_failed_turn";

    internal bool AutoRetryFailedTurn() => Setting(AutoRetrySetting)=="1";

    internal void SetAutoRetryFailedTurn(bool enabled) => Atomic(() =>
    {
        Exec("INSERT OR REPLACE INTO settings VALUES($p0,$p1)",AutoRetrySetting,enabled?"1":"0");
        if (!enabled) CancelInterruptRetries();
    });

    internal void TakeOverInterrupt(string window,string? grantHash)
    {
        if (grantHash==null) return;
        Atomic(() =>
        {
            if (InterruptRun(window,grantHash)==null)
                throw new WorkbenchError("当前平台终端已切换，请刷新后重试",WorkbenchFailure.Conflict);
            MarkInterruptTakeover(window);
        });
    }

    private void MarkInterruptTakeover(string window)
    {
        Exec("UPDATE windows SET interrupt_takeover_at=max(interrupt_takeover_at,$p1) WHERE id=$p0",
            window,DateTimeOffset.UtcNow.UtcTicks);
        CancelInterruptRetries(window);
    }

    private void CancelInterruptRetries(string? window=null)
    {
        Exec("""
            UPDATE agent_interrupt SET retry_due=NULL WHERE retry_due IS NOT NULL
                AND ($p0 IS NULL OR task IN (SELECT id FROM inbox WHERE target=$p0))
            """,window);
        Exec("""
            UPDATE inbox SET state='cancelled',acknowledged=1,wake_requested=0
            WHERE source=$p1 AND ($p0 IS NULL OR target=$p0) AND state IN ('pending','writing','delivery_uncertain') AND acknowledged=0
            """,window,InboxItem.InterruptRetrySource);
    }

    private const string ExpectsInterruptReply = """
        coalesce(i.reply_policy,CASE WHEN i.source IN ('workbench-user','workbench-pane-user')
            OR i.reply_to IS NULL AND i.return_hint IS NOT NULL THEN 'required' ELSE 'none' END)<>'none'
        """;

    private const string OpenInterruptTask = $"""
        i.state='delivered' AND i.acknowledged=0 AND i.work_state NOT IN ('completed','replied','need_info')
        AND i.source NOT IN ('workbench-confirmation','workbench-restart','workbench-interrupt-retry')
        AND coalesce(a.alerted,0)=0 AND {ExpectsInterruptReply}
        """;

    private const string NoPendingDownstreamReply = $"""
        NOT EXISTS(SELECT 1 FROM inbox i WHERE i.source=w.id AND i.acknowledged=0 AND {ExpectsInterruptReply}
            AND i.state IN ('pending','writing','delivery_uncertain','delivered') AND i.work_state NOT IN ('completed','replied'))
        """;

    private const string InterruptWaits = $"""
        NOT EXISTS(SELECT 1 FROM inbox i WHERE i.target=w.id AND i.acknowledged=0
            AND i.state IN ('pending','writing','delivery_uncertain') AND i.id IS NOT $p2)
        AND {NoPendingDownstreamReply}
        AND NOT EXISTS(SELECT 1 FROM inbox i WHERE i.target=w.id AND i.acknowledged=0 AND i.state='delivered' AND i.work_state='need_info')
        AND NOT EXISTS(SELECT 1 FROM user_confirmations c WHERE c.requester=w.id AND c.status IN ('pending','running'))
        AND NOT EXISTS(SELECT 1 FROM session_continuation j WHERE j.window_id=w.id AND j.stage IN ('queued','starting','handoff'))
        """;

    private List<string> InterruptTasks(string window,string? run,string? original,bool exited) => Read($"""
        SELECT i.id FROM inbox i LEFT JOIN agent_interrupt a ON a.task=i.id
        WHERE i.target=$p0 AND {OpenInterruptTask}
          AND (a.retry_due IS NULL OR $p3)
          AND (i.id=$p2 AND (i.delivered_run=$p1 OR i.working_run=$p1)
               OR i.work_state='working' AND i.working_run=$p1
               OR $p3 AND a.retry_run=$p1)
        ORDER BY i.rowid
        """,row=>row.GetString(0),window,run,original,exited);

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

    internal (string Topic,string Post,string Notice)? RecordInterrupt(string windowId,string reason,string summary,
        string? run,long? startedAt,string? reference,InterruptRecovery? recovery)
    {
        (string Topic,string Post,string Notice)? result=null;
        Atomic(() =>
        {
            var window=Window(windowId);
            var topic=Topic(window.TopicId);
            if (topic.Status!="active" || HasInterruptConfirmation(windowId)) return;
            if (startedAt is long start && Read("""
                SELECT 1 FROM windows WHERE id=$p0 AND interrupt_takeover_at<>0 AND interrupt_takeover_at>=$p1
                """,_=>true,windowId,start).Count>0) return;
            if (recovery!=null)
            {
                run=InterruptRun(windowId,recovery.GrantHash);
                if (run==null || !window.PlatformInbox) return;
            }
            string? original=InterruptOriginal(windowId,reference);
            var tasks=InterruptTasks(windowId,run,original,exited:recovery==null);
            if (recovery!=null && original!=null && tasks.Contains(original) && window.AutoReceive &&
                !window.DedicatedReadOnly && AutoRetryFailedTurn() && Exec("""
                    INSERT INTO agent_interrupt(task,auto_retried,retry_due,retry_run) VALUES($p0,1,$p1,$p2)
                    ON CONFLICT(task) DO UPDATE SET auto_retried=1,retry_due=excluded.retry_due,retry_run=excluded.retry_run
                    WHERE agent_interrupt.auto_retried=0 AND agent_interrupt.alerted=0
                    """,original,recovery.RetryAt,run)==1)
                tasks.Remove(original);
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
            string detail=$"@{window.Name} 异常停工 · {reason}\n未结案 MSG_ID：{taskList}"+(summary.Length==0?"":"\n"+summary);
            SaveChat(post,sender,detail,[]);
            RecordAlert(post,"interrupt",window.Name);
            result=(topic.Id,post,detail);
        });
        return result;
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
            bool eligible=idle && CanResumeInterrupt(retry.Task);
            if (Exec("""
                UPDATE agent_interrupt SET retry_due=NULL WHERE task=$p0 AND retry_due=$p1
                """,retry.Task,retry.Due)!=1 || !eligible) return;

            string id=Guid.NewGuid().ToString("N");
            string replyGuide=RetryReplyGuidance(Preview(retry.Task));
            string text=$"【工作台自动续办，仅此一次】原 MSG_ID：{retry.Task}。{replyGuide}，遇到阻塞请说明。先核对已有外部操作结果，需要再次执行时请重新发起所需确认。";
            Exec("""
                INSERT INTO inbox(id,source,target,sender,text,files,document,state,topic_id,created_at,native_offer,native_offered_at,reply_policy)
                SELECT $p1,$p2,i.target,'工作台', $p3,'[]',0,'pending',i.topic_id,CURRENT_TIMESTAMP,
                    CASE WHEN w.active_terminal_mode='platform' OR w.engine='dsh' THEN 'deferred-automatic' END,unixepoch(),'none'
                FROM inbox i JOIN windows w ON w.id=i.target WHERE i.id=$p0
                """,retry.Task,id,InboxItem.InterruptRetrySource,text);
            Exec("UPDATE agent_interrupt SET retry_message=$p1 WHERE task=$p0",retry.Task,id);
            queued=true;
        });
        return queued;
    }

    private static string RetryReplyGuidance(InboxItem original)
    {
        if (original.Source is InboxItem.ChatUser or InboxItem.PaneUser or InboxItem.ScheduleSource)
            return $"请接着完成并向 {InboxItem.ChatUserAddress} 关联原编号回复";
        if (!string.IsNullOrWhiteSpace(original.ReturnHint))
            return $"请接着完成并按原回信指引关联原编号回复（原发件人：{original.From}；{original.ReturnHint}）";
        string target=string.IsNullOrWhiteSpace(original.From) ? "原发件人" :
            original.From.StartsWith("@",StringComparison.Ordinal) ? original.From : "@"+original.From;
        return $"请接着完成并向 {target} 关联原编号回复（勿误回 {InboxItem.ChatUserAddress}）";
    }

    private bool CanResumeInterrupt(string task,string? retryMessage=null)
    {
        if (!AutoRetryFailedTurn()) return false;
        string? window=Read($"""
            SELECT i.target FROM agent_interrupt a JOIN inbox i ON i.id=a.task
            JOIN windows w ON w.id=i.target AND w.topic_id=i.topic_id
            JOIN topics t ON t.id=w.topic_id AND t.status='active'
            WHERE a.task=$p0 AND {OpenInterruptTask}
              AND w.online=1 AND w.closed=0 AND w.auto_receive=1
              AND a.retry_run=w.grant_hash||':'||coalesce(w.session,'')
              AND a.retry_message IS $p1
              AND {InterruptWaits}
              AND NOT EXISTS(SELECT 1 FROM fed_incoming f JOIN fed_grant g ON g.id=f.grant_id
                             WHERE f.local=i.id AND (g.status<>'approved' OR g.paused=1))
            """,row=>row.GetString(0),task,retryMessage,retryMessage).SingleOrDefault();
        if (window==null || DedicatedReader(window)) return false;
        var item=Preview(task);
        return item.Source!="peer-mailbox" || GroupTerminalAllowed(item);
    }

    private bool CancelUnavailableInterruptRetry(InboxItem item)
    {
        if (item.Source!=InboxItem.InterruptRetrySource) return false;
        if (Read("SELECT task FROM agent_interrupt WHERE retry_message=$p0",row=>row.GetString(0),item.Id)
            .SingleOrDefault() is { } task && CanResumeInterrupt(task,item.Id)) return false;
        Exec("UPDATE inbox SET state='cancelled',acknowledged=1 WHERE id=$p0",item.Id);
        return true;
    }

    internal bool KeepClaimedInterruptRetry(string id) => AtomicResult(() =>
    {
        var item=Preview(id);
        return item.Source==InboxItem.InterruptRetrySource && item.State=="writing" && !CancelUnavailableInterruptRetry(item);
    });
}
