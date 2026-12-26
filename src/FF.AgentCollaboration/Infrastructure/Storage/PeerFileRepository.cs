using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Text;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class PeerFileRepository(StoreSession db)
{
    private static readonly HashSet<string> PeerExtensions = new(
        [
            ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".pdf", ".rtf", ".odt", ".ods", ".odp", ".wps", ".et", ".dps",
            ".md", ".txt", ".csv", ".tsv", ".log", ".json", ".yaml", ".yml", ".xml",
            ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".heic", ".heif", ".avif", ".tif", ".tiff",
            ".mp3", ".wav", ".m4a", ".aac", ".ogg", ".flac", ".opus", ".amr",
            ".mp4", ".webm", ".mov", ".mkv", ".avi", ".m4v", ".mpeg", ".mpg",
            ".zip", ".gz", ".tar", ".tgz", ".rar", ".7z", ".bz2", ".xz"
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal string PeerDirectory => Path.Combine(db.Root, "federation-inbox");

    internal static int PeerAttachmentLimit(string name) =>
        name.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? WorkbenchStore.PeerFileLimit : WorkbenchStore.PeerBinaryLimit;

    internal static void ValidatePeerBytes(string name, byte[] bytes)
    {
        if (!name.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) return;
        if (bytes.Contains((byte)0)) throw new FederationException(415, "invalid_markdown");
        try { StrictUtf8.GetCharCount(bytes); }
        catch (DecoderFallbackException) { throw new FederationException(415, "invalid_markdown"); }
    }

    internal static string SafePeerName(string value, bool outgoing = false)
    {
        string ext = Path.GetExtension(value);
        if (value.Length > 255 || !PeerExtensions.Contains(ext))
        {
            // 对端协议保留稳定错误码。本地发送失败时告诉用户应移除哪份附件。
            const string code = "file_type_not_allowed";
            if (!outgoing) throw new FederationException(415, code);
            string error = value.Length > 255 ? "跨端附件文件名超过 255 个字符，请缩短后重试"
                : $"跨端协作不支持「{Path.GetFileName(value)}」的文件格式，请移除该附件或转换格式后再发送";
            throw new FederationException(415, code, new { error, code });
        }
        string leaf = value.Replace('\\', '/').Split('/')[^1][..^ext.Length];
        string stem = Regex.Replace(leaf, @"[^\p{L}\p{Nd}_-]", "_");
        if (stem.Length > 48) stem = stem[..48];
        if (stem.Length == 0 || Regex.IsMatch(stem, @"^(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$", RegexOptions.IgnoreCase)) stem = "document";
        return stem + ext.ToLowerInvariant();
    }

    internal string PeerPath(string relative)
    {
        string path = Path.GetFullPath(relative, PeerDirectory);
        if (!path.StartsWith(PeerDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new FederationException(403, "invalid_file");
        TopicArchive.CheckPath(path);
        return path;
    }

    internal string UploadOwner(string token, string node)
    {
        var grant = new PeerAccessRepository(db).Grant(new PeerAccessRepository(db).AuthorizePeer(token, node));
        if (grant.Paused || !grant.AllowUpload) throw new FederationException(403, "upload_disabled");
        return grant.Id;
    }

    internal string BindPeerFile(string owner, string id, string message)
    {
        id = WorkbenchInput.Id(id);
        string relative = db.Read("""
            SELECT relative FROM fed_file WHERE owner=$p0 AND id=$p1 AND
            (expires_at IS NULL OR expires_at>unixepoch()) AND (bound=$p2 OR (bound IS NULL AND created>unixepoch()-1800))
            """, r => r.GetString(0), owner, WorkbenchInput.Id(id), message).SingleOrDefault() ?? throw new FederationException(409, "invalid_upload");
        string path = PeerPath(relative);
        if (!File.Exists(path)) throw new FederationException(410, "file_expired");
        if (db.Exec("UPDATE fed_file SET bound=$p1 WHERE id=$p0 AND owner=$p2", id, message, owner) != 1)
            throw new FederationException(409, "invalid_upload");
        return path;
    }

    internal (string Name, byte[] Bytes) PeerReplyFile(string token, string node, string id)
    {
        string owner = new PeerAccessRepository(db).AuthorizePeer(token, node);
        var file = db.Read("""
            SELECT f.name,f.relative FROM fed_file f JOIN fed_reply_doc d ON d.file_id=f.id
            WHERE d.grant_id=$p0 AND f.owner=$p0 AND f.id=$p1
            """, r => (r.GetString(0), r.GetString(1)), owner, WorkbenchInput.Id(id)).SingleOrDefault();
        if (file.Item1 == null) throw new FederationException(404, "file_expired");
        return (file.Item1, ReadPeerBytes(PeerPath(file.Item2)));
    }

    internal static byte[] ReadPeerBytes(string path)
    {
        using var guard = WorkspaceDirectoryGuard.Open(Path.GetDirectoryName(path)!);
        using var file = guard.Read(path);
        return WorkbenchStore.PeerBytes(file, CancellationToken.None).GetAwaiter().GetResult();
    }

    internal object PeerStorage() => db.Read("SELECT count(*),coalesce(sum(size),0) FROM fed_file",
        r => new { files = r.GetInt64(0), bytes = r.GetInt64(1) }).Single();
}
