using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Infrastructure.Storage;

// [01、03、04] 窗口启动配置、Grant 及收件均由同一个本机 SQLite 数据库管理。
internal sealed partial class WorkbenchStore(string root, bool create = false, string? databaseFile = null) : LocalState(databaseFile ?? Path.Combine(root, "workbench.sqlite"), create)
{
    internal string DataDirectory => root;
    private string LegacyHandoffs => Path.Combine(root, "handoffs");
    internal long DataVersion => Read("PRAGMA data_version", row => row.GetInt64(0)).Single();
    private string? handoffDirectory;
    private string Handoffs => handoffDirectory ??= CurrentHandoffs();
    private string CurrentHandoffs(string? fallback = null) => Read("SELECT value FROM settings WHERE key='handoffs'", row => row.GetString(0)).SingleOrDefault() ?? fallback ?? LegacyHandoffs;

    internal void Initialize(string? requestedProject, string handoffs, string archiveRoot, bool standalone,
        bool keepArchive = false, bool keepHandoffs = false, bool projectArchives = false)
    {
        Exec("PRAGMA journal_mode=WAL");
        Atomic(() =>
        {
            var columns = Read("PRAGMA table_info(windows)", row => row.GetString(1));
            bool upgrade = columns.Count != 0 && !columns.Contains("auto_receive");
            if (upgrade) Exec("ALTER TABLE windows RENAME TO chat_windows");
            Exec("""
                CREATE TABLE IF NOT EXISTS settings(key TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS handoff_cleanup(path TEXT PRIMARY KEY COLLATE NOCASE);
                CREATE TABLE IF NOT EXISTS windows(
                    id TEXT PRIMARY KEY, name TEXT NOT NULL COLLATE NOCASE, engine TEXT NOT NULL, project TEXT NOT NULL,
                    model TEXT, session TEXT, effort TEXT, mode TEXT, grant_hash TEXT,
                    auto_receive INTEGER NOT NULL DEFAULT 0, online INTEGER NOT NULL DEFAULT 0, closed INTEGER NOT NULL DEFAULT 0
                );
                CREATE UNIQUE INDEX IF NOT EXISTS terminal_open_history ON windows(engine, session) WHERE closed=0 AND session IS NOT NULL;
                CREATE TABLE IF NOT EXISTS inbox(
                    id TEXT PRIMARY KEY, source TEXT NOT NULL, target TEXT NOT NULL, sender TEXT NOT NULL,
                    text TEXT NOT NULL, files TEXT NOT NULL, document INTEGER NOT NULL, return_hint TEXT, state TEXT NOT NULL,
                    document_ref TEXT
                );
                CREATE INDEX IF NOT EXISTS terminal_waiting_inbox ON inbox(target)
                    WHERE state IN ('pending','writing','delivery_uncertain');
                """);
            if (upgrade) Exec("""
                INSERT INTO windows(id,name,engine,project,model,session)
                SELECT id,name,engine,project,model,session FROM chat_windows
                """);
            // [T04–T05] 旧记录沿用自身 ID。新引用记录保存项目路径或托管文档的原始 ID。
            if (!Read("PRAGMA table_info(inbox)", row => row.GetString(1)).Contains("document_ref"))
                Exec("ALTER TABLE inbox ADD COLUMN document_ref TEXT");
            if (!Read("PRAGMA table_info(inbox)", row => row.GetString(1)).Contains("reply_policy"))
                Exec("ALTER TABLE inbox ADD COLUMN reply_policy TEXT");
            if (!Read("PRAGMA table_info(windows)", row => row.GetString(1)).Contains("session_title"))
                Exec("ALTER TABLE windows ADD COLUMN session_title TEXT");
            foreach (var column in new[] {"terminal_mode", "active_terminal_mode"})
                if (!columns.Contains(column)) Exec($"ALTER TABLE windows ADD COLUMN {column} TEXT");
            if (!columns.Contains("session_model"))
                Exec("ALTER TABLE windows ADD COLUMN session_model TEXT");
            if (requestedProject != null) SaveProject(requestedProject);
            if (!Read("PRAGMA table_info(windows)", row => row.GetString(1)).Contains("approval"))
                Exec("ALTER TABLE windows ADD COLUMN approval TEXT");
            if (!Read("PRAGMA table_info(windows)", row => row.GetString(1)).Contains("receive_mode"))
                Exec("ALTER TABLE windows ADD COLUMN receive_mode TEXT NOT NULL DEFAULT 'queued'");
            Exec("UPDATE windows SET receive_mode='queued' WHERE engine=$p0 AND receive_mode='immediate'",EngineNames.CodeBuddy);
            // 这三种引擎在旧版无法勾选自动接收。只升级一次，之后尊重每个窗口的开关。
            if (Exec("INSERT OR IGNORE INTO settings VALUES('native_inbox_v2','1')") == 1)
                Exec("UPDATE windows SET auto_receive=1 WHERE closed=0 AND engine IN ('qwen','codebuddy','zcode')");
            InitializeTopics();
            InitializeChat();
            InitializeTeamProposals();
            InitializeConfirmations();
            InitializePluginConfirmations();
            InitializeSchedules();
            InitializeSecrets();
            InitializeEmailWindows();
            InitializeDevices();
            if (!Read("PRAGMA table_info(windows)", row => row.GetString(1)).Contains("role"))
                Exec("ALTER TABLE windows ADD COLUMN role TEXT; ALTER TABLE windows ADD COLUMN new_session_pending INTEGER NOT NULL DEFAULT 0");
            if (!columns.Contains("launch_model_pending"))
                Exec("""
                    ALTER TABLE windows ADD COLUMN launch_model_pending INTEGER NOT NULL DEFAULT 0;
                    UPDATE windows SET launch_model_pending=1 WHERE new_session_pending=1 AND session IS NULL;
                    """);
            InitializeManagedMcps();
            InitializeManagedSkills();
            InitializePlugins();
            if (!columns.Contains("auto_start")) Exec("ALTER TABLE windows ADD COLUMN auto_start INTEGER NOT NULL DEFAULT 0");
            if (!columns.Contains("allow_platform_update")) Exec("ALTER TABLE windows ADD COLUMN allow_platform_update INTEGER NOT NULL DEFAULT 0");
            InitializeRestartTasks();
            InitializeSessionContinuation();
            Exec("CREATE TABLE IF NOT EXISTS copilot_session_archives(session TEXT PRIMARY KEY)");
            bool customPaths = CustomPaths;
            if (projectArchives) Exec("INSERT OR IGNORE INTO settings VALUES('project_archive_layout','1')");
            // 旧库可能保存了目录但还没有 custom_paths。普通重开应沿用当时的路径与交接模式。
            string insert = keepArchive ? "INSERT OR IGNORE" : "INSERT OR REPLACE";
            Exec($"{insert} INTO settings VALUES('standalone_handoffs',$p0)", standalone ? "1" : "0");
            if (!customPaths) Exec($"{insert} INTO settings VALUES('archive_root',$p0)", archiveRoot);
            if (!Read("PRAGMA table_info(inbox)", row => row.GetString(1)).Contains("created_at"))
                Exec("ALTER TABLE inbox ADD COLUMN created_at TEXT");
            if (!Read("PRAGMA table_info(inbox)", row => row.GetString(1)).Contains("acknowledged"))
                Exec("ALTER TABLE inbox ADD COLUMN acknowledged INTEGER NOT NULL DEFAULT 0");
            if (!Read("PRAGMA table_info(inbox)", row => row.GetString(1)).Contains("wake_requested"))
                Exec("ALTER TABLE inbox ADD COLUMN wake_requested INTEGER NOT NULL DEFAULT 0");
            InitializeFederation();
            InitializeGroupCollaboration();
            if (!Read("PRAGMA table_info(inbox)",row=>row.GetString(1)).Contains("working_run"))
                Exec("ALTER TABLE inbox ADD COLUMN working_run TEXT");
            if (!Read("PRAGMA table_info(inbox)",row=>row.GetString(1)).Contains("working_reported_at"))
                Exec("ALTER TABLE inbox ADD COLUMN working_reported_at INTEGER");
            Exec("CREATE INDEX IF NOT EXISTS inbox_wake_target ON inbox(target) WHERE wake_requested=1 AND state='pending' AND acknowledged=0");
            Exec("CREATE INDEX IF NOT EXISTS inbox_topic_recent ON inbox(topic_id); CREATE INDEX IF NOT EXISTS inbox_source_recent ON inbox(source)");
            Exec("""
                CREATE INDEX IF NOT EXISTS inbox_working_target ON inbox(target,topic_id)
                WHERE state='delivered' AND work_state='working' AND acknowledged=0
                """);
            if (ProjectArchives)
                RestoreHandoffsOnStartup(LegacyHandoffs);
            else if (!customPaths) RestoreHandoffsOnStartup(keepHandoffs ? CurrentHandoffs(handoffs) : handoffs);
            Exec("DELETE FROM settings WHERE key='backup_source'");
            Exec("UPDATE windows SET grant_hash=NULL, online=0 WHERE online=1 OR grant_hash IS NOT NULL");
            Exec("UPDATE inbox SET state='delivery_uncertain' WHERE state='writing'");
            if (!Read("PRAGMA table_info(inbox)", row => row.GetString(1)).Contains("native_offer"))
                Exec("ALTER TABLE inbox ADD COLUMN native_offer TEXT");
            if (!Read("PRAGMA table_info(inbox)", row => row.GetString(1)).Contains("native_offered_at"))
                Exec("ALTER TABLE inbox ADD COLUMN native_offered_at INTEGER");
            InitializeDelivery();
            InitializeInterrupts();
            InitializeIdleSleep(columns);
            if (!Read("PRAGMA table_info(windows)", row => row.GetString(1)).Contains("channel_confirmed"))
                Exec("ALTER TABLE windows ADD COLUMN channel_confirmed INTEGER NOT NULL DEFAULT 0");
            Exec("UPDATE inbox SET native_offer=NULL WHERE state='pending' AND native_offer IN ('queued','immediate')");
        });
        Exec("CREATE TABLE IF NOT EXISTS released_sessions(window_id TEXT PRIMARY KEY,session TEXT NOT NULL)");
        Exec("CREATE TABLE IF NOT EXISTS task_workspaces(id TEXT PRIMARY KEY,name TEXT NOT NULL,topic TEXT NOT NULL,project TEXT NOT NULL,path TEXT NOT NULL UNIQUE,branch TEXT NOT NULL)");
        InitializeUpdateAuthorizations();
        foreach (string id in Read("""
            SELECT DISTINCT t.id FROM topics t JOIN windows w ON w.topic_id=t.id
            WHERE t.status='finished' AND (w.closed=0 OR w.session IS NOT NULL)
            """,r=>r.GetString(0))) ReleaseArchivedWindows(id);
        foreach (var topic in Topics().Where(topic => topic.Folder == null))
            Atomic(() =>
            {
                BindArchive(topic, null);
                if (topic.Status == "finished") WriteCollaborationLog(Topic(topic.Id));
            });
    }

    private bool CustomPaths => Read("SELECT 1 FROM settings WHERE key='custom_paths'", row => row.GetInt32(0)).Count != 0;
    private void SaveArchiveRoot(string directory) =>
        Exec("INSERT OR REPLACE INTO settings(key,value) VALUES('archive_root',$p0)", directory);

    internal void SetPaths(string? archive, string? handoffs)
    {
        string archiveRoot = StorageDirectories.PrepareDirectory(archive), handoffRoot = StorageDirectories.PrepareDirectory(handoffs);
        Atomic(() =>
        {
            ChangeHandoffDirectory(handoffRoot);
            SaveArchiveRoot(archiveRoot);
            Exec("INSERT OR IGNORE INTO settings VALUES('custom_paths','1')");
        });
    }

    internal (string Archive, string Handoffs) Directories => (ArchiveRoot, Handoffs);

    private List<string> RegisteredHandoffs() =>
        Read("SELECT DISTINCT coalesce(document_ref,id) FROM inbox WHERE document=1", row => row.GetString(0));

    private void RestoreHandoffsOnStartup(string directory)
    {
        Directory.CreateDirectory(directory);
        if (ProjectFolders.Same(Handoffs, directory)) return;
        foreach (string reference in RegisteredHandoffs().Where(reference => !Path.IsPathFullyQualified(reference)))
            CopyRegisteredHandoff(reference, directory);
        SaveHandoffDirectory(directory);
    }

    private void ChangeHandoffDirectory(string directory)
    {
        // 用户主动改目录时一并归集旧话题的托管正文，校验目标文件内容。
        bool changingRoot = !ProjectFolders.Same(Handoffs, directory);
        foreach (string reference in RegisteredHandoffs().Where(reference => changingRoot || Path.IsPathFullyQualified(reference)))
            CopyRegisteredHandoff(reference, directory);
        SaveHandoffDirectory(directory);
    }

    private void CopyRegisteredHandoff(string reference, string directory)
    {
        bool absolute = Path.IsPathFullyQualified(reference);
        string id = absolute ? Path.GetFileNameWithoutExtension(reference) : reference;
        if (!Guid.TryParseExact(id, "N", out _)) throw new WorkbenchError("托管交接文档编号无效", WorkbenchFailure.Conflict);
        string oldPath = DocumentPath(Handoffs, reference);
        string newPath = DocumentPath(directory, id);
        bool available = WorkbenchMigration.TryCopyExistingFile(oldPath, newPath) || File.Exists(newPath);
        if (!available)
            Console.Error.WriteLine($"历史交接文档 {id} 缺失，保留原引用并继续。");
        if (absolute || !available)
        {
            RememberHandoffs(Path.GetDirectoryName(oldPath)!);
            Exec("UPDATE inbox SET document_ref=$p0 WHERE document=1 AND coalesce(document_ref,id)=$p1",
                available ? id : oldPath, reference);
        }
    }

    private void SaveHandoffDirectory(string directory)
    {
        if (!ProjectFolders.Same(Handoffs, directory)) RememberHandoffs(Handoffs);
        Exec("INSERT INTO settings VALUES('handoffs',$p0) ON CONFLICT(key) DO UPDATE SET value=excluded.value", directory);
        handoffDirectory = directory;
    }

    private void RememberHandoffs(string path) =>
        Exec("INSERT OR IGNORE INTO settings VALUES('handoffs.previous.' || $p0,$p0)", path);
}
