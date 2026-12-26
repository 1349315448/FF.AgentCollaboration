using Microsoft.Data.Sqlite;

namespace FF.AgentCollaboration.Infrastructure.Storage;

// P0 与工作台共用投递的认领条件和短事务。各自拥有业务表和数据库文件。
internal abstract class LocalState : IDisposable
{
    private readonly SqliteConnection database;
    private readonly SqliteSchema schema;

    protected LocalState(string path, bool create, SqliteSchema schema)
    {
        if (create && !OperatingSystem.IsWindows() && !File.Exists(path))
        {
            try
            {
                using var privateFile = new FileStream(path, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew, Access = FileAccess.Write,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                });
            }
            catch (IOException) when (File.Exists(path)) { /* SQLite coordinates existing database access. */ }
        }
        this.schema = schema;
        database = schema.Open(path, create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite, timeout: 10);
    }

    protected int SchemaVersion => schema.CheckVersion(database);

    protected void InitializeSchema(Action<int> initialize)
    {
        schema.CheckVersion(database);
        Exec("PRAGMA journal_mode=WAL");
        schema.Migrate(database, Atomic, initialize);
    }

    private int ownerThread;
    private SqliteTransaction? transaction;
    private bool writable;

    // 仓储只借用当前同步用例的命令能力，不能取得连接、提交事务或延长事务寿命。
    internal sealed class StoreSession(LocalState owner, SqliteTransaction scope, string root)
    {
        internal string Root => root;

        private void CheckScope()
        {
            if (Volatile.Read(ref owner.ownerThread) != Environment.CurrentManagedThreadId || owner.transaction != scope)
                throw new InvalidOperationException("存储会话已结束或不属于当前线程");
        }

        internal List<T> Read<T>(string sql, Func<SqliteDataReader, T> map, params object?[] values)
        {
            CheckScope();
            return owner.Read(sql, map, values);
        }

        internal int Exec(string sql, params object?[] values)
        {
            CheckScope();
            return owner.Exec(sql, values);
        }
    }

    protected StoreSession Borrow(string root) =>
        new(this, transaction ?? throw new InvalidOperationException("仓储需要活动事务"), root);

    private SqliteCommand Command(string sql, object?[] values)
    {
        int thread = Volatile.Read(ref ownerThread);
        if (thread != 0 && thread != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("不能跨线程使用存储事务");
        var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        for (int index = 0; index < values.Length; index++)
            command.Parameters.AddWithValue("$p" + index, values[index] ?? DBNull.Value);
        return command;
    }

    protected int Exec(string sql, params object?[] values)
    {
        using var command = Command(sql, values);
        if (transaction != null && !writable)
            throw new InvalidOperationException("只读快照不能写入");
        return command.ExecuteNonQuery();
    }

    protected List<T> Read<T>(string sql, Func<SqliteDataReader, T> map, params object?[] values)
    {
        using var command = Command(sql, values);
        using var rows = command.ExecuteReader();
        var result = new List<T>();
        while (rows.Read()) result.Add(map(rows));
        return result;
    }

    protected void Atomic(Action action) => Atomic(() => { action(); return true; });

    protected T Atomic<T>(Func<T> action) => InTransaction(write: true, action);

    protected void ReadSnapshot(Action read) => ReadSnapshot(() => { read(); return true; });

    protected T ReadSnapshot<T>(Func<T> read) => InTransaction(write: false, read);

    private T InTransaction<T>(bool write, Func<T> action)
    {
        int thread = Environment.CurrentManagedThreadId;
        int previous = Interlocked.CompareExchange(ref ownerThread, thread, 0);
        if (previous != 0)
        {
            // 插件、确认卡等同步回调仍可经门面复用外层事务。只有最外层决定提交。
            if (previous != thread || transaction == null)
                throw new InvalidOperationException("存储会话正在使用");
            if (write && !writable)
                throw new InvalidOperationException("只读快照不能升级为写事务");
            return action();
        }

        try
        {
            // Microsoft.Data.Sqlite 对非延迟写事务执行 BEGIN IMMEDIATE。异常由 Dispose 回滚。
            using var scope = database.BeginTransaction(deferred: !write);
            transaction = scope;
            writable = write;
            T result = action();
            if (write) scope.Commit();
            else scope.Rollback();
            return result;
        }
        finally
        {
            transaction = null;
            writable = false;
            Volatile.Write(ref ownerThread, 0);
        }
    }

    internal static string? Optional(SqliteDataReader row, int column) =>
        row.IsDBNull(column) ? null : row.GetString(column);

    internal bool Claim(string eventId) =>
        Exec("UPDATE events SET state='in_flight', attempts=attempts+1 WHERE id=$p0 AND state='pending'", eventId) == 1;

    internal void Started(string eventId, string? turn) =>
        Exec("""
            UPDATE events SET started=coalesce(started,CURRENT_TIMESTAMP), turn=coalesce(turn,$p1)
            WHERE id=$p0 AND state='in_flight'
            """, eventId, turn);

    public void Dispose() => database.Dispose();
}
