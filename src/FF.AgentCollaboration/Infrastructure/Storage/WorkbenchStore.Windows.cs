using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Engines;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private const string AgentColumns = """
        id,name,engine,project,model,session,effort,mode,auto_receive,online,topic_id,session_title,approval,receive_mode,role,new_session_pending,
        EXISTS(SELECT 1 FROM topics t WHERE t.id=windows.topic_id AND t.leader_window_id=windows.id),launch_model_pending,auto_start,allow_platform_update,
        EXISTS(SELECT 1 FROM settings WHERE key='peer_reader.' || windows.id AND value='1'),session_model,terminal_mode,active_terminal_mode,auto_batch,
        EXISTS(SELECT 1 FROM secret_permissions p WHERE p.window_id=windows.id AND p.manage=1),
        EXISTS(SELECT 1 FROM secret_permissions p WHERE p.window_id=windows.id AND p.access=1)
        """;

    private static AgentWindow Agent(SqliteDataReader row) => new(row.GetString(0), row.GetString(1), row.GetString(2),
        row.GetString(3), Optional(row, 4), Optional(row, 5), Optional(row, 6), Optional(row, 7), row.GetBoolean(8), row.GetBoolean(9), row.GetString(10))
        { SessionTitle = Optional(row, 11), Approval = Optional(row, 12), ReceiveMode = row.GetString(13), Role = Optional(row,14), NewSessionPending = row.GetBoolean(15), IsLeader = row.GetBoolean(16), LaunchModelPending = row.GetBoolean(17), AutoStart = row.GetBoolean(18), AllowPlatformUpdate = row.GetBoolean(19), DedicatedReadOnly = row.GetBoolean(20), SessionModel = Optional(row,21), TerminalMode = Optional(row,22), ActiveTerminalMode = Optional(row,23), AutoBatch = row.GetBoolean(24), AllowSecretManage = !row.GetBoolean(20) && row.GetBoolean(25), AllowSecretAccess = !row.GetBoolean(20) && row.GetBoolean(26) };

    // Copilot 旧表沿用原 ID。Claude 用独立前缀以免两个引擎碰巧使用相同 UUID。
    internal HashSet<string> ArchivedSessions(string engine)
    {
        string prefix = engine == "copilot" ? "" : engine + ":";
        return Read("SELECT session FROM copilot_session_archives", row => row.GetString(0))
            .Where(id => id.StartsWith(prefix, StringComparison.Ordinal)).Select(id => id[prefix.Length..]).ToHashSet(StringComparer.Ordinal);
    }
    internal void SetArchive(string engine, string id, bool archived) =>
        Exec(archived ? "INSERT OR IGNORE INTO copilot_session_archives VALUES($p0)" :
            "DELETE FROM copilot_session_archives WHERE session=$p0", engine == "copilot" ? id : engine + ":" + id);

    internal List<AgentWindow> Windows() => Read($"SELECT {AgentColumns} FROM windows WHERE closed=0 ORDER BY rowid", Agent);
    internal AgentWindow Window(string id) => Read($"SELECT {AgentColumns} FROM windows WHERE id=$p0 AND closed=0", Agent, id)
        .SingleOrDefault() ?? throw new WorkbenchError("这个 Agent 窗格不存在或已释放", WorkbenchFailure.NotFound);

    internal static string NewGrant() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    internal void AddWindow(AgentWindow agent)
    {
        if (Exec("""
            INSERT INTO windows(id,name,engine,project,model,session,effort,mode,topic_id,auto_receive,role,approval,new_session_pending,launch_model_pending,terminal_mode,receive_mode)
            SELECT $p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,id,$p9,$p10,$p11,$p12,$p13,$p14,$p15 FROM topics WHERE id=$p8 AND status='active'
            """, agent.Id, agent.Name, agent.Engine, agent.Project, agent.Model, agent.Session, agent.Effort, agent.Mode, agent.TopicId, agent.AutoReceive, agent.Role,
            agent.Approval, agent.NewSessionPending, agent.LaunchModelPending, agent.TerminalMode,
            (agent.TerminalMode ?? PlatformTerminalHost.DefaultMode(agent.Engine)) == "platform" && agent.Engine is "codex" or "traecli" or "zcode" or "claude" ? "immediate" : "queued") == 0)
            throw new WorkbenchError("请先重新打开这个话题", WorkbenchFailure.Conflict);
    }
    internal void RenameWindow(string id, string name)
    {
        try
        {
            if (Exec("UPDATE windows SET name=$p1 WHERE id=$p0 AND closed=0", id, name) == 0)
                throw new WorkbenchError("这个 Agent 窗格不存在或已释放", WorkbenchFailure.NotFound);
        }
        catch (SqliteException error) when (error.SqliteExtendedErrorCode == 2067)
        {
            throw new WorkbenchError("这个话题已有同名 Agent", WorkbenchFailure.Conflict);
        }
    }
    internal void RemoveUnstartedWindow(string id) => Atomic(() =>
    {
        if (Exec("DELETE FROM windows WHERE id=$p0 AND online=0", id) != 0)
        {
            ClearLeader(id);
            Exec("DELETE FROM team_assignments WHERE window_id=$p0", id);
        }
    });
    internal void SaveConfiguration(AgentWindow w) =>
        Exec("""
            UPDATE windows SET name=$p1,role=$p2,engine=$p3,model=$p4,effort=$p5,mode=$p6,approval=$p7,
                session_model=CASE WHEN session IS $p8 AND engine=$p3 THEN session_model END,
                session=$p8,session_title=$p9,new_session_pending=$p10,launch_model_pending=$p11,auto_start=$p12,allow_platform_update=$p13,terminal_mode=$p14,
                receive_mode=CASE WHEN $p15=0 THEN 'queued' ELSE receive_mode END,auto_batch=$p16 WHERE id=$p0 AND closed=0
            """, w.Id,w.Name,w.Role,w.Engine,w.Model,w.Effort,w.Mode,w.Approval,w.Session,w.SessionTitle,w.NewSessionPending,w.LaunchModelPending,w.AutoStart,w.AllowPlatformUpdate,w.TerminalMode,w.SupportsImmediateReceive,w.AutoBatch);

    internal void RequestNative(string grant,string session)
    {
        if (Exec("UPDATE windows SET terminal_mode='native' WHERE grant_hash=$p0 AND session=$p1 AND active_terminal_mode='platform' AND engine<>'dsh' AND online=1 AND closed=0",Hash(grant),session)!=1)
            throw new WorkbenchError("该终端不能切换到原生终端");
    }
    internal void SavePlatformMetadata(AgentWindow w) =>
        Exec("UPDATE windows SET name=$p1,role=$p2,terminal_mode=$p3,auto_start=$p4,allow_platform_update=$p5,auto_batch=$p6 WHERE id=$p0 AND closed=0",
            w.Id,w.Name,w.Role,w.TerminalMode,w.AutoStart,w.AllowPlatformUpdate,w.AutoBatch);
    internal void StartConfigured(AgentWindow w, string grant) => Atomic(() => { SaveConfiguration(w); Start(w, grant); });

    internal void Start(AgentWindow window, string grant) =>
        Exec("""
            UPDATE inbox SET native_offer=CASE WHEN native_offer='manual' THEN 'manual' END,native_offered_at=unixepoch()
            WHERE target=$p0 AND state='pending' AND native_offer IS NOT NULL;
            UPDATE windows SET grant_hash=$p1,online=1,idle_sleeping=0,new_session_pending=0,launch_model_pending=0,channel_confirmed=0,active_terminal_mode=$p5,session_model=NULL,session=$p2,session_title=$p3,approval=$p4,interrupt_takeover_at=0 WHERE id=$p0 AND closed=0
            """,
            window.Id, Hash(grant), window.Session, window.SessionTitle, window.Approval, window.ActiveTerminalMode);
    internal void RestoreSession(AgentWindow previous) =>
        Exec("UPDATE windows SET grant_hash=NULL,online=0,idle_sleeping=0,session=$p1,session_title=$p2,approval=$p3,new_session_pending=$p4,launch_model_pending=$p5 WHERE id=$p0 AND closed=0",
            previous.Id, previous.Session, previous.SessionTitle, previous.Approval, previous.NewSessionPending, previous.LaunchModelPending);
    internal bool TrackCopilotSession(AgentWindow window, string session, string title) =>
        Exec("""
            UPDATE windows SET session=$p1,session_title=$p2,new_session_pending=0,session_model=NULL
            WHERE id=$p0 AND closed=0 AND online=1 AND engine='copilot' AND session IS $p3
              AND NOT EXISTS(SELECT 1 FROM windows other WHERE other.id<>$p0 AND other.closed=0
                AND other.engine='copilot' AND other.session=$p1 COLLATE NOCASE)
            """, window.Id, session, title, window.Session) != 0;
    internal bool IsUnusedQwenSession(string window,string session) => Setting("qwen_unused." + window) == session;

    internal void SetUnusedQwenSession(string window,string? session)
    {
        string key = "qwen_unused." + window;
        if (session == null) Exec("DELETE FROM settings WHERE key=$p0", key);
        else SetSetting(key, session);
    }

    internal void PlatformSession(string grant,string? expected,string session,string? title,bool newQwenSession=false) => Atomic(() =>
    {
        if (Exec("""
            UPDATE windows SET session=$p2,session_title=$p3,new_session_pending=0,session_model=NULL
            WHERE grant_hash=$p0 AND online=1 AND closed=0 AND session IS $p1 AND (active_terminal_mode='platform' OR engine='dsh')
            AND NOT EXISTS(SELECT 1 FROM windows other WHERE other.id<>windows.id AND other.closed=0
               AND other.engine=windows.engine AND other.session=$p2 COLLATE NOCASE)
            """,Hash(grant),expected,session,title)!=1)
            throw new WorkbenchError("会话已被其他窗口占用或当前绑定已变更",WorkbenchFailure.Conflict);
        if (expected != session)
        {
            var window = Caller(grant);
            if (window.Engine == "qwen") SetUnusedQwenSession(window.Id, newQwenSession ? session : null);
        }
    });

    internal void PlatformOptions(string grant,string session,string? model,string? effort,string? display,string? approval,bool updateEffort=false) =>
        Exec("""
            UPDATE windows SET model=COALESCE($p2,model),session_model=COALESCE($p4,session_model),
              effort=CASE WHEN $p6=1 THEN $p3 ELSE COALESCE($p3,effort) END,
              approval=COALESCE($p5,approval),launch_model_pending=0
            WHERE grant_hash=$p0 AND online=1 AND closed=0 AND session=$p1 AND (active_terminal_mode='platform' OR engine='dsh')
            """,Hash(grant),session,model,effort,display,approval,updateEffort ? 1 : 0);

    internal void Offline(string id) => Exec("UPDATE windows SET grant_hash=NULL,online=0,idle_sleeping=0 WHERE id=$p0", id);
    internal bool BindAntigravitySession(string grant, string session) => Exec("""
        UPDATE windows SET session_model=CASE WHEN session=$p1 THEN session_model END,session=$p1,new_session_pending=0 WHERE grant_hash=$p0 AND engine='antigravity' AND online=1 AND closed=0
          AND NOT EXISTS(SELECT 1 FROM windows other WHERE other.id<>windows.id AND other.engine='antigravity'
            AND other.closed=0 AND other.session=$p1 COLLATE NOCASE)
        """,Hash(grant),session)==1;
    internal bool ObserveModel(AgentWindow window, string? model)
    {
        if (string.IsNullOrWhiteSpace(model) || model.Length > 160 || model.Any(char.IsControl) ||
            model == window.SessionModel || window.Session == null) return false;
        return Exec("""
            UPDATE windows SET session_model=$p3,
                model=CASE WHEN launch_model_pending=0 AND model IS $p4 THEN $p3 ELSE model END
            WHERE id=$p0 AND engine=$p1 AND session=$p2 AND online=1 AND closed=0
                AND coalesce(active_terminal_mode,'native')='native' AND session_model IS NOT $p3
            """, window.Id,window.Engine,window.Session,model,window.Model) == 1;
    }
    internal void StopWindow(string id) => Atomic(() => { ClearWake(id); Offline(id); });
    internal void Close(string id) => Atomic(() =>
    {
        Exec("UPDATE windows SET grant_hash=NULL,online=0,idle_sleeping=0,closed=1 WHERE id=$p0", id);
        ClearLeader(id);
    });
    private void ClearLeader(string id) => Exec("UPDATE topics SET leader_window_id=NULL WHERE leader_window_id=$p0", id);
    internal void AutoReceive(string id, bool? enabled, string? mode, bool? batch = null) => Atomic(() =>
    {
        Exec("UPDATE windows SET auto_receive=COALESCE($p1,auto_receive),receive_mode=COALESCE($p2,receive_mode),auto_batch=COALESCE($p3,auto_batch) WHERE id=$p0 AND closed=0", id, enabled, mode, batch);
        Exec("""
            UPDATE inbox SET native_offer=NULL WHERE target=$p0 AND state='pending' AND native_offer IN ('queued','immediate')
            AND NOT EXISTS(SELECT 1 FROM windows w WHERE w.id=$p0 AND w.auto_receive=1 AND w.receive_mode=inbox.native_offer)
            """,id);
    });
    internal AgentWindow Caller(string grant) =>
        Read($"SELECT {AgentColumns} FROM windows WHERE grant_hash=$p0 AND online=1 AND closed=0 AND EXISTS(SELECT 1 FROM topics t WHERE t.id=windows.topic_id AND status='active')", Agent, Hash(grant)).SingleOrDefault()
        ?? throw new WorkbenchError("Agent 连接已失效", WorkbenchFailure.Forbidden);
}
