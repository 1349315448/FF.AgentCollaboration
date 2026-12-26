using FF.AgentCollaboration.Domain;
using Microsoft.Data.Sqlite;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    internal static readonly SqliteSchema Schema = new("工作台", 1, RecognizeLegacy);

    // 未标版的库包括早期聊天窗口、独立话题和已有完整工作台。不能把 P0 的同名 windows 当成聊天表。
    private static void RecognizeLegacy(SqliteConnection db)
    {
        if (SqliteSchema.IsEmpty(db)) return;
        var windows = SqliteSchema.Columns(db, "windows");
        var topics = SqliteSchema.Columns(db, "topics");
        var inbox = SqliteSchema.Columns(db, "inbox");
        var settings = SqliteSchema.Columns(db, "settings");
        if (windows.Count == 0 && topics.Count == 0 && inbox.Count == 0)
            throw UnknownSchema();
        RequireIfPresent(windows, ["id", "name", "engine", "project", "model", "session"]);
        if (windows.Contains("auto_receive"))
            RequireIfPresent(windows, ["effort", "mode", "grant_hash", "online", "closed"]);
        RequireIfPresent(topics, ["id", "name", "project", "goal", "status", "folder", "created_at", "finished_at"]);
        RequireIfPresent(inbox, ["id", "source", "target", "sender", "text", "files", "document", "return_hint", "state"]);
        RequireIfPresent(settings, ["key", "value"]);

        static void RequireIfPresent(HashSet<string> columns, string[] required)
        {
            if (columns.Count != 0 && !columns.IsSupersetOf(required)) throw UnknownSchema();
        }

        static WorkbenchError UnknownSchema() => new("无法识别旧工作台数据库结构。", WorkbenchFailure.Conflict);
    }

    private void MigrateLegacyWindows()
    {
        var columns = Read("PRAGMA table_info(windows)", row => row.GetString(1));
        bool upgrade = columns.Count != 0 && !columns.Contains("auto_receive");
        if (upgrade) Exec("ALTER TABLE windows RENAME TO chat_windows");
        Exec("""
            CREATE TABLE IF NOT EXISTS settings(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS windows(
                id TEXT PRIMARY KEY, name TEXT NOT NULL COLLATE NOCASE, engine TEXT NOT NULL, project TEXT NOT NULL,
                model TEXT, session TEXT, effort TEXT, mode TEXT, grant_hash TEXT,
                auto_receive INTEGER NOT NULL DEFAULT 0, online INTEGER NOT NULL DEFAULT 0, closed INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS inbox(
                id TEXT PRIMARY KEY, source TEXT NOT NULL, target TEXT NOT NULL, sender TEXT NOT NULL,
                text TEXT NOT NULL, files TEXT NOT NULL, document INTEGER NOT NULL, return_hint TEXT, state TEXT NOT NULL,
                document_ref TEXT
            );
            """);
        if (upgrade) Exec("""
            INSERT INTO windows(id,name,engine,project,model,session)
            SELECT id,name,engine,project,model,session FROM chat_windows
            """);
    }
}
