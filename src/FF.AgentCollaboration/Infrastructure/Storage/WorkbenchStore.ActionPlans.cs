using System.Text.Json;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    // No replay payload on disk. A crashed process cannot turn an uncertain result into another invocation.
    private void InitializeActionPlans() => Exec("""
        CREATE TABLE IF NOT EXISTS action_runs(
            request TEXT PRIMARY KEY, digest TEXT NOT NULL, card TEXT, status TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS action_targets(
            id TEXT PRIMARY KEY, project TEXT, window_id TEXT, plugin TEXT, profile TEXT,
            server TEXT, tool TEXT, scope TEXT UNIQUE, description TEXT, revision TEXT);
        CREATE TRIGGER IF NOT EXISTS forget_action_targets AFTER DELETE ON managed_plugins BEGIN
            DELETE FROM action_targets WHERE plugin=OLD.id;
        END;
        CREATE TRIGGER IF NOT EXISTS revoke_action_targets AFTER UPDATE OF access ON secret_permissions WHEN NEW.access=0 BEGIN
            DELETE FROM action_targets WHERE window_id=NEW.window_id;
        END;
        """);

    internal sealed record ActionRun(string Digest,string? Card,string Status);
    internal ActionRun? FindAction(string request) => Read("""
        SELECT r.digest,r.card,coalesce(c.status,r.status)
        FROM action_runs r LEFT JOIN user_confirmations c ON c.id=r.card WHERE r.request=$p0
        """,r=>new ActionRun(r.GetString(0),Optional(r,1),r.GetString(2)),request).SingleOrDefault();

    internal string? StartAction(string grant,string request,string digest,UserConfirmationRequest approval,bool automatic)
    {
        string? card=null;
        Atomic(()=>{
            var caller=Caller(grant);
            if(DedicatedReader(caller.Id)) throw new WorkbenchError("审阅窗口不可执行计划",WorkbenchFailure.Forbidden);
            var topic=Topic(caller.TopicId);
            if(topic.Status!="active" || FindAction(request)!=null)
                throw new WorkbenchError("小组已归档或任务已受理",WorkbenchFailure.Conflict);
            card=Guid.NewGuid().ToString("N");
            WriteConfirmation(card,ChatOrigin.From(caller),topic.Project,approval);
            if(automatic)ClaimConfirmationCore(caller.TopicId,card);
            Exec("INSERT INTO action_runs VALUES($p0,$p1,$p2,$p3)",request,digest,card,automatic?"running":"pending");
        });
        return card;
    }

    internal UserConfirmation FlowCard(string topic,string id) => Confirmation(topic,id);

    internal void ActionProgress(string id,UserConfirmationResult result)
    {
        if(Exec("UPDATE user_confirmations SET result=$p1 WHERE id=$p0 AND status='running'",
            id,JsonSerializer.Serialize(result))!=1)
            throw new WorkbenchError("计划卡片已失效",WorkbenchFailure.Conflict);
    }

    internal string? TargetGrant(string scope) =>
        Read("SELECT id FROM action_targets WHERE scope=$p0",r=>r.GetString(0),scope).SingleOrDefault();

    internal void SaveTarget(string project,string window,string plugin,string profile,string server,
        string tool,string scope,string description,string revision) =>
        Exec("INSERT OR IGNORE INTO action_targets VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p9)",
            Guid.NewGuid().ToString("N"),project,window,plugin,profile,server,tool,scope,description,revision);

    internal void RemoveTargets(string project,string window,string plugin,string profile,string server,string tool) =>
        Exec("DELETE FROM action_targets WHERE project=$p0 AND window_id=$p1 AND plugin=$p2 AND profile=$p3 AND server=$p4 AND tool=$p5",
            project,window,plugin,profile,server,tool);

    internal IEnumerable<ToolGrant> TargetGrants() => Read("""
        SELECT g.id,g.project,g.window_id,w.name,g.plugin,g.server,g.tool,g.scope,g.profile,coalesce(s.enabled,1),g.description,g.revision
        FROM action_targets g JOIN windows w ON w.id=g.window_id LEFT JOIN plugin_operation_switch s
        ON s.project=g.project AND s.plugin=g.plugin WHERE w.closed=0 ORDER BY g.id
        """,r=>new ToolGrant(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetString(5),
            r.GetString(6),r.GetString(7),r.GetString(8),r.GetBoolean(9),r.GetString(10),r.GetString(11)));
}
