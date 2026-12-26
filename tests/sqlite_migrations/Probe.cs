using FF.AgentCollaboration.Coordination;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;
using Microsoft.Data.Sqlite;

// Only built by check_sqlite_migrations.py, against the host project in an isolated artifacts directory.
string root = Path.GetFullPath(args[1]);
string project = Path.Combine(root, "project");
var files = new KnowledgeFiles(project, root);
try
{
    switch (args[0])
    {
        case "storage":
            StoreTransactions.Run(root);
            break;
        case "workbench":
        case "open":
        case "upgraded-by-peer":
            using (var store = new WorkbenchStore(root, create: args[0] != "open"))
            {
                if (args[0] == "open") break;
                if (args[0] == "upgraded-by-peer")
                {
                    using var peer = new SqliteConnection(new SqliteConnectionStringBuilder {
                        DataSource = Path.Combine(root, "workbench.sqlite"), Pooling = false
                    }.ToString());
                    peer.Open();
                    using var upgrade = peer.CreateCommand();
                    upgrade.CommandText = "PRAGMA user_version=93";
                    upgrade.ExecuteNonQuery();
                }
                store.Initialize(project, Path.Combine(root, "handoffs"), Path.Combine(root, "archive"), standalone: true);
                if (store.ProjectList().Current != project) throw new Exception("project");
                foreach (var window in store.Windows())
                    if (store.Topic(window.TopicId).Project != project) throw new Exception("window topic");
            }
            break;
        case "commit-failure":
            using (var store = new CommitFailure(root)) store.Migrate();
            break;
        case "backup":
            WorkbenchMigration.Backup(root, args[2], online: false);
            break;
        case "p0":
        case "create":
            using (var state = new State(root, create: args[0] == "create"))
            {
                if (state.Events().Count != 2 || state.ProtocolEvidence().Count != 2)
                    throw new Exception("events");
            }
            break;
        case "knowledge":
            KnowledgeIndex.Open(files, _ => true);
            break;
        case "sync":
            KnowledgeIndex.Open(files, index =>
            {
                index.Synchronize(files, _ => ("project", null, null), CancellationToken.None);
                return index.Search(new("fixture"), null, null).Single();
            });
            break;
        case "indexed":
            KnowledgeIndex.SearchIndexed(files, new("fixture"),
                new("w", "name", "codex", project, null, null, null, null, false, false, "t")).Single();
            break;
        case "ledger":
            if (DshLedger.Read(root, "fixture")?.Samples.Count != 7) throw new Exception("samples");
            break;
        default:
            throw new ArgumentException(args[0]);
    }
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error);
    return 1;
}

// Exercise the production BEGIN/COMMIT/ROLLBACK path. This fails on COMMIT, after user_version was written.
sealed class CommitFailure(string root) : LocalState(Path.Combine(root, "failure.sqlite"), true, new("fixture", 1))
{
    internal void Migrate()
    {
        Exec("PRAGMA foreign_keys=ON");
        InitializeSchema(_ => Exec("""
            CREATE TABLE parent(id INTEGER PRIMARY KEY);
            CREATE TABLE child(id INTEGER REFERENCES parent(id) DEFERRABLE INITIALLY DEFERRED);
            INSERT INTO child VALUES(1);
            """));
    }
}
