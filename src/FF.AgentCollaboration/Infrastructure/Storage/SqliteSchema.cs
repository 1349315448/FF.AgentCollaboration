using FF.AgentCollaboration.Domain;
using Microsoft.Data.Sqlite;

namespace FF.AgentCollaboration.Infrastructure.Storage;

// 每个库独立解释 user_version。版本检查不能依赖读取新版才认识的表或触发器。
internal sealed class SqliteSchema(string name, int current, Action<SqliteConnection>? recognizeLegacy = null)
{
    internal SqliteConnection Open(string path, SqliteOpenMode mode, int timeout = 30)
    {
        // 最后一个可写连接关闭时 SQLite 会自动 checkpoint。先以只读方式检查仍在 WAL 中的版本。
        if (mode != SqliteOpenMode.ReadOnly && File.Exists(path + "-wal"))
        {
            using var reader = Connect(SqliteOpenMode.ReadOnly);
        }
        return Connect(mode);

        SqliteConnection Connect(SqliteOpenMode access)
        {
            var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = access, Pooling = false, DefaultTimeout = timeout
            }.ToString());
            try
            {
                db.Open();
                CheckVersion(db);
                return db;
            }
            catch { db.Dispose(); throw; }
        }
    }

    internal int CheckVersion(SqliteConnection db)
    {
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        int version = Convert.ToInt32(command.ExecuteScalar());
        RequireSupported(version);
        if (version < current) recognizeLegacy?.Invoke(db);
        return version;
    }

    internal void RequireSupported(int version)
    {
        if (version < 0 || version > current)
            throw new WorkbenchError($"{name}数据库版本 {version} 不受支持，当前最高支持 {current}。请使用匹配的程序打开。", WorkbenchFailure.Conflict);
    }

    // 调用方沿用各自的 BEGIN IMMEDIATE 和回滚策略。等到写锁后必须重新判版。
    internal void Migrate(SqliteConnection db, Action<Action> transaction, Action<int> initialize)
    {
        transaction(() =>
        {
            int version = CheckVersion(db);
            initialize(version);
            if (version == current) return;
            using var command = db.CreateCommand();
            command.CommandText = $"PRAGMA user_version={current}";
            command.ExecuteNonQuery();
        });
    }

    internal static bool IsEmpty(SqliteConnection db)
    {
        using var command = db.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_schema WHERE name NOT GLOB 'sqlite_*' LIMIT 1";
        return command.ExecuteScalar() == null;
    }

    internal static HashSet<string> Columns(SqliteConnection db, string table)
    {
        using var command = db.CreateCommand();
        command.CommandText = "SELECT name FROM pragma_table_info($table)";
        command.Parameters.AddWithValue("$table", table);
        using var rows = command.ExecuteReader();
        var columns = new HashSet<string>();
        while (rows.Read()) columns.Add(rows.GetString(0));
        return columns;
    }
}
