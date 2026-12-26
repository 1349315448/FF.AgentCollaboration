using System.Buffers.Binary;
using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using Microsoft.Data.Sqlite;

namespace FF.AgentCollaboration.Infrastructure.Storage;

// Markdown 是源数据，本表可丢弃。以文件时间和大小同步，FTS5 仅索引真正发生变化的文档。
internal sealed class KnowledgeIndex : IDisposable
{
    // v1 仅表示已经按归档规则失效过缓存，不保证有建档排序列。v2 包含完整的索引结构。
    private static readonly SqliteSchema Schema = new("知识索引", 2);
    private const string Tables = """
        CREATE TABLE IF NOT EXISTS documents(
            path TEXT NOT NULL UNIQUE, modified INTEGER NOT NULL, size INTEGER NOT NULL, scope TEXT NOT NULL,
            topic_id TEXT, agent_id TEXT, title TEXT NOT NULL, theme TEXT, keywords TEXT NOT NULL,
            owner TEXT, status TEXT, updated_at TEXT NOT NULL, created_at TEXT, document_id TEXT
        );
        CREATE VIRTUAL TABLE IF NOT EXISTS knowledge_fts USING fts5(title, theme, keywords, owner, body, tokenize='trigram');
        """;

    private readonly SqliteConnection database;

    private KnowledgeIndex(string path,bool readOnly=false)
    {
        database = Schema.Open(path, readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate, readOnly ? 1 : 5);
        try
        {
            using var trust = Command("PRAGMA trusted_schema=OFF");
            trust.ExecuteNonQuery();
            if (readOnly) return;
            CheckDocuments();
            using var journal = Command("PRAGMA journal_mode=MEMORY");
            journal.ExecuteNonQuery();
            Schema.Migrate(database, Transaction, InitializeIndex);
        }
        catch { database.Dispose(); throw; }
    }

    private HashSet<string> CheckDocuments()
    {
        if (SqliteSchema.IsEmpty(database)) return [];
        var columns = SqliteSchema.Columns(database, "documents");
        if (!columns.IsSupersetOf(["path", "modified", "size", "scope",
                "topic_id", "agent_id", "title", "theme", "keywords", "owner", "status", "updated_at"]))
            throw new WorkbenchError("无法识别知识索引结构。", WorkbenchFailure.Conflict);
        return columns;
    }

    private void InitializeIndex(int version)
    {
        var columns = CheckDocuments();
        using var fts = Command("SELECT type FROM pragma_table_list WHERE schema='main' AND name='knowledge_fts'");
        var existing = fts.ExecuteScalar();
        if (existing is not (null or "virtual"))
            throw new WorkbenchError("无法识别知识全文索引结构。", WorkbenchFailure.Conflict);
        bool invalidate = version == 0 || existing == null;
        using var command = Command(Tables);
        command.ExecuteNonQuery();
        if (columns.Count > 0)
            foreach (string column in new[] { "created_at", "document_id" })
            {
                if (columns.Contains(column)) continue;
                using var add = Command($"ALTER TABLE documents ADD COLUMN {column} TEXT");
                add.ExecuteNonQuery();
                invalidate = true;
            }
        if (invalidate)
        {
            using var refresh = Command("UPDATE documents SET modified=-1");
            refresh.ExecuteNonQuery();
        }
        using var verify = Command("SELECT rowid,title,theme,keywords,owner,body FROM knowledge_fts LIMIT 1");
        verify.ExecuteScalar();
    }

    // Task delivery can use the current index without waiting for a Markdown scan or repair.
    internal static KnowledgeHit[] SearchIndexed(KnowledgeFiles files,KnowledgeQuery query,AgentWindow caller)
    {
        string path=Path.Combine(files.IndexDirectory,"knowledge.db");
        if (!File.Exists(path)) return [];
        using var guard=WorkspaceDirectoryGuard.Open(files.IndexDirectory);
        foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" }) TopicArchive.CheckPath(path+suffix);
        using var handle=File.OpenHandle(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite);
        WorkspaceDirectoryGuard.VerifyFile(handle,path);
        if (OperatingSystem.IsMacOS()) handle.Dispose();
        using var index=new KnowledgeIndex(path,readOnly:true);
        return index.Search(query,caller,null);
    }

    private SqliteCommand Command(string sql, params (string Key, object? Value)[] parameters)
    {
        var command = database.CreateCommand();
        command.CommandText = sql;
        foreach (var (key, value) in parameters) command.Parameters.AddWithValue(key, value ?? DBNull.Value);
        return command;
    }

    internal static T Open<T>(KnowledgeFiles files, Func<KnowledgeIndex, T> operation)
    {
        string directory = files.IndexDirectory;
        KnowledgeFiles.EnsureDirectory(directory);
        using var guard = WorkspaceDirectoryGuard.Open(directory);
        string path = Path.Combine(directory, "knowledge.db");
        foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" }) TopicArchive.CheckPath(path + suffix);
        T Run()
        {
            using var handle = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
            WorkspaceDirectoryGuard.VerifyFile(handle, path);
            // macOS 上验证句柄的文件锁会妨碍 SQLite 初始化，索引目录仍由目录句柄保护。
            if (OperatingSystem.IsMacOS()) handle.Dispose();
            using var index = new KnowledgeIndex(path);
            return operation(index);
        }
        try { return Run(); }
        catch (SqliteException error) when (error.SqliteErrorCode is 11 or 26)
        {
            // 路径、文件身份与版本全部复核完毕才能删除第一个文件。
            string[] suffixes = ["", "-journal", "-wal", "-shm"];
            foreach (var suffix in suffixes) TopicArchive.CheckPath(path + suffix);
            CheckRebuildVersion(path);
            foreach (var suffix in suffixes) File.Delete(path + suffix);
            return Run();
        }
    }

    private static void CheckRebuildVersion(string path)
    {
        // 截断或页数损坏时，SQLite 在返回 PRAGMA 之前就可能报 11/26。
        // 只用文件头中的大端 user_version 拒绝不兼容版本，绝不用它决定迁移起点。
        using (var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            WorkspaceDirectoryGuard.VerifyFile(handle, path);
            Span<byte> header = stackalloc byte[64];
            if (RandomAccess.Read(handle, header, 0) == header.Length && header.StartsWith("SQLite format 3\0"u8))
                Schema.RequireSupported(BinaryPrimitives.ReadInt32BigEndian(header[60..]));
        }
        // 尚未合并的页面可能有更新的版本。无法读取已提交版本时原样保留，不能猜测 WAL 内容。
        if (new FileInfo(path + "-wal") is { Exists: true, Length: > 0 })
        {
            using var reader = Schema.Open(path, SqliteOpenMode.ReadOnly, timeout: 5);
        }
    }

    private void Transaction(Action changes)
    {
        using var begin = Command("BEGIN IMMEDIATE");
        begin.ExecuteNonQuery();
        try
        {
            changes();
            using var commit = Command("COMMIT");
            commit.ExecuteNonQuery();
        }
        catch
        {
            using var rollback = Command("ROLLBACK");
            rollback.ExecuteNonQuery();
            throw;
        }
    }

    internal void Update(KnowledgeDocument document)
    {
        using var check = Command("""
            SELECT 1 FROM documents WHERE path=$path AND modified=$modified AND size=$size
                AND topic_id IS $topic AND agent_id IS $agent
            """, ("$path", document.Path), ("$modified", document.Modified.Ticks), ("$size", document.Size),
            ("$topic", document.Frontmatter.TopicId), ("$agent", document.Frontmatter.AgentId));
        if (check.ExecuteScalar() == null) Transaction(() => Upsert(document));
    }

    internal void Synchronize(KnowledgeFiles files, Func<string, (string Scope, string? TopicId, string? AgentId)?> identify, CancellationToken ct)
    {
        var previous = new Dictionary<string, (long Modified, long Size, string? TopicId, string? AgentId)>(StringComparer.Ordinal);
        using (var command = Command("SELECT path,modified,size,topic_id,agent_id FROM documents"))
        using (var rows = command.ExecuteReader())
            while (rows.Read())
                previous.Add(rows.GetString(0), (rows.GetInt64(1), rows.GetInt64(2), Optional(rows, 3), Optional(rows, 4)));
        var changed = new List<(string Path, string Scope, string? TopicId, string? AgentId)>();
        foreach (var file in files.Scan(ct))
        {
            if (identify(file.Path) is not { } address) continue;
            if (previous.Remove(file.Path, out var stamp) && stamp == (file.Modified.Ticks, file.Size, address.TopicId, address.AgentId)) continue;
            changed.Add((file.Path, address.Scope, address.TopicId, address.AgentId));
        }
        if (previous.Count == 0 && changed.Count == 0) return;
        Transaction(() =>
        {
            foreach (string missing in previous.Keys) Remove(missing);
            foreach (var file in changed)
            {
                ct.ThrowIfCancellationRequested();
                KnowledgeDocument document;
                try { document = files.Read(file.Path, file.Scope, file.TopicId, file.AgentId); }
                catch (Exception error) when (error is WorkbenchError or FileNotFoundException or DirectoryNotFoundException)
                {
                    // 格式错误、移动或冒充链接的文件不能保留旧索引正文。
                    Remove(file.Path);
                    continue;
                }
                Upsert(document);
            }
        });
    }

    private static string? Optional(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetString(index);

    private void Remove(string path)
    {
        using var command = Command("""
            DELETE FROM knowledge_fts WHERE rowid=(SELECT rowid FROM documents WHERE path=$path);
            DELETE FROM documents WHERE path=$path
            """, ("$path", path));
        command.ExecuteNonQuery();
    }

    private void Upsert(KnowledgeDocument doc)
    {
        var meta = doc.Frontmatter;
        Remove(doc.Path);
        using var command = Command("""
            INSERT INTO documents(path,modified,size,scope,topic_id,agent_id,title,theme,keywords,owner,status,updated_at,created_at,document_id)
            VALUES($path,$modified,$size,$scope,$topic,$agent,$title,$theme,$keywords,$owner,$status,$updated,$created,$id);
            INSERT INTO knowledge_fts(rowid,title,theme,keywords,owner,body)
            VALUES(last_insert_rowid(),$title,$theme,$terms,$owner,$body)
            """, ("$path", doc.Path), ("$modified", doc.Modified.Ticks), ("$size", doc.Size), ("$scope", meta.Scope), ("$topic", meta.TopicId),
            ("$agent", meta.AgentId), ("$title", meta.Title), ("$theme", meta.Theme), ("$keywords", JsonSerializer.Serialize(meta.Keywords)),
            ("$owner", meta.Owner), ("$status", meta.Status), ("$updated", meta.Updated),
            ("$created", meta.Created), ("$id", meta.Id), ("$terms", string.Join(' ', meta.Keywords)), ("$body", doc.Body));
        command.ExecuteNonQuery();
    }

    internal KnowledgeHit[] Search(KnowledgeQuery query, AgentWindow? caller, string? recordsPrefix)
    {
        var predicates = new List<string>
        {
            "($scope IS NULL OR d.scope=$scope)",
            "($topic IS NULL OR d.scope='project' OR d.topic_id=$topic)",
            "($agent IS NULL OR d.agent_id=$agent)",
            "($caller IS NULL OR d.scope!='agent' OR d.agent_id=$caller)",
            "($theme IS NULL OR instr(lower(d.theme), lower($theme))>0)"
        };
        var parameters = new List<(string, object?)>
        {
            ("$scope",query.Scope), ("$topic",query.TopicId), ("$agent",query.AgentId), ("$caller",caller?.Id),
            ("$theme",query.Theme), ("$limit",Math.Clamp(query.Limit ?? 50, 1, 100)), ("$offset", query.Offset)
        };
        if (!query.IncludeArchived)
        {
            predicates.Add("lower(trim(coalesce(d.status,''))) NOT IN ('archive','archived','归档','已归档')");
            predicates.Add("substr(lower(d.path),1,16) <> 'project/history/'");
            foreach (string segment in new[] { "archive", "archives", "archived", "归档" })
            {
                string name = "$archive" + parameters.Count;
                predicates.Add($"instr('/'||lower(d.path),{name})=0");
                parameters.Add((name,"/"+segment+"/"));
            }
        }
        if (recordsPrefix != null)
        {
            predicates.Add("d.scope='topic' AND substr(d.path,1,length($records))=$records COLLATE NOCASE");
            parameters.Add(("$records", recordsPrefix));
        }
        string[] terms = (query.Query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        string[] fts = terms.Where(term => term.EnumerateRunes().Count() >= 3).ToArray();
        if (fts.Length > 0)
        {
            predicates.Add("knowledge_fts MATCH $match");
            parameters.Add(("$match", string.Join(" AND ", fts.Select(term => "\"" + term.Replace("\"", "\"\"") + "\""))));
        }
        foreach (string term in terms.Except(fts))
        {
            string name = "$term" + parameters.Count;
            predicates.Add($"instr(lower(coalesce(f.title,'')||' '||coalesce(f.theme,'')||' '||coalesce(f.keywords,'')||' '||coalesce(f.owner,'')||' '||f.body),lower({name}))>0");
            parameters.Add((name, term));
        }
        foreach (string tag in query.Keywords ?? [])
        {
            string name = "$tag" + parameters.Count;
            predicates.Add($"EXISTS(SELECT 1 FROM json_each(d.keywords) WHERE value={name} COLLATE NOCASE)");
            parameters.Add((name, tag));
        }

        string fragment = fts.Length == 0 ? "substr(f.body,1,240)" : "snippet(knowledge_fts,-1,'','',' … ',20)";
        string order = fts.Length == 0 ? "" : "bm25(knowledge_fts),";
        if (recordsPrefix == null && terms.Length == 0 && (query.Keywords == null || query.Keywords.Length == 0))
            order += "CASE WHEN d.scope='topic' AND instr(lower(d.path),'/records/')>0 THEN 1 ELSE 0 END,";
        order += recordsPrefix == null ? "d.updated_at DESC," : "d.created_at DESC,d.document_id DESC,";
        using var command = Command($"""
            SELECT d.path,d.scope,d.topic_id,d.agent_id,d.title,d.theme,d.keywords,d.owner,d.status,{fragment},d.updated_at
            FROM documents d JOIN knowledge_fts f ON f.rowid=d.rowid
            WHERE {string.Join(" AND ",predicates)}
            ORDER BY {order} d.path LIMIT $limit OFFSET $offset
            """, parameters.ToArray());
        using var rows = command.ExecuteReader();
        var result = new List<KnowledgeHit>();
        while (rows.Read())
        {
            string snippet = Optional(rows,9) ?? "";
            result.Add(new(rows.GetString(0), rows.GetString(1), Optional(rows,2), Optional(rows,3), rows.GetString(4),
                Optional(rows,5), JsonSerializer.Deserialize<string[]>(rows.GetString(6)) ?? [], Optional(rows,7), Optional(rows,8),
                snippet[..Math.Min(snippet.Length,240)], rows.GetString(10)));
        }
        return result.ToArray();
    }

    public void Dispose() => database.Dispose();
}
