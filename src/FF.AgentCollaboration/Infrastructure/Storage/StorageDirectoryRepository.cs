using System.Text.Json;
using System.Text;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using Microsoft.Data.Sqlite;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class StorageDirectoryRepository(StoreSession db)
{
    internal string LegacyHandoffs => Path.Combine(db.Root, "handoffs");

    internal string Handoffs => CurrentHandoffs();

    internal string CurrentHandoffs(string? fallback = null) => db.Read("SELECT value FROM settings WHERE key='handoffs'", row => row.GetString(0)).SingleOrDefault() ?? fallback ?? LegacyHandoffs;

    internal bool CustomPaths => db.Read("SELECT 1 FROM settings WHERE key='custom_paths'", row => row.GetInt32(0)).Count != 0;

    internal void SaveArchiveRoot(string directory) =>
        db.Exec("INSERT OR REPLACE INTO settings(key,value) VALUES('archive_root',$p0)", directory);

    internal (string Archive, string Handoffs) Directories => (ArchiveRoot, Handoffs);

    private List<string> RegisteredHandoffs() =>
        db.Read("SELECT DISTINCT coalesce(document_ref,id) FROM inbox WHERE document=1", row => row.GetString(0));

    internal void RestoreHandoffsOnStartup(string directory)
    {
        Directory.CreateDirectory(directory);
        if (ProjectFolders.Same(Handoffs, directory)) return;
        foreach (string reference in RegisteredHandoffs().Where(reference => !Path.IsPathFullyQualified(reference)))
            CopyRegisteredHandoff(reference, directory);
        SaveHandoffDirectory(directory);
    }

    internal void ChangeHandoffDirectory(string directory)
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
            db.Exec("UPDATE inbox SET document_ref=$p0 WHERE document=1 AND coalesce(document_ref,id)=$p1",
                available ? id : oldPath, reference);
        }
    }

    private void SaveHandoffDirectory(string directory)
    {
        if (!ProjectFolders.Same(Handoffs, directory)) RememberHandoffs(Handoffs);
        db.Exec("INSERT INTO settings VALUES('handoffs',$p0) ON CONFLICT(key) DO UPDATE SET value=excluded.value", directory);
    }

    private void RememberHandoffs(string path) =>
        db.Exec("INSERT OR IGNORE INTO settings VALUES('handoffs.previous.' || $p0,$p0)", path);

    internal static string DocumentPath(string directory, string reference) =>
        Path.IsPathFullyQualified(reference) ? reference : Path.Combine(directory, reference + ".md");

    internal string ArchiveRoot => db.Read("SELECT value FROM settings WHERE key='archive_root'", row => row.GetString(0)).Single();

    internal void SavePaths(string archive, string handoffs)
    {
        ChangeHandoffDirectory(handoffs);
        SaveArchiveRoot(archive);
        db.Exec("INSERT OR IGNORE INTO settings VALUES('custom_paths','1')");
    }
}
