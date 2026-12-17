using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializeSecrets()
    {
        Exec("""
        CREATE TABLE IF NOT EXISTS managed_secrets(
            id TEXT PRIMARY KEY, name TEXT NOT NULL COLLATE NOCASE, project TEXT NOT NULL,
            description TEXT, revision TEXT NOT NULL, ciphertext BLOB NOT NULL, kind TEXT NOT NULL DEFAULT 'text',
            file_name TEXT, content_type TEXT, byte_size INTEGER, plain INTEGER NOT NULL DEFAULT 0,
            UNIQUE(project,name));
        CREATE TABLE IF NOT EXISTS secret_permissions(
            window_id TEXT PRIMARY KEY, manage INTEGER NOT NULL, access INTEGER NOT NULL);
        """);
        var columns=Read("PRAGMA table_info(managed_secrets)",row=>row.GetString(1));
        if(!columns.Contains("plain")) Exec("ALTER TABLE managed_secrets ADD COLUMN plain INTEGER NOT NULL DEFAULT 0");
        if(!columns.Contains("file_name")) Exec("ALTER TABLE managed_secrets ADD COLUMN file_name TEXT");
        if(!columns.Contains("content_type")) Exec("ALTER TABLE managed_secrets ADD COLUMN content_type TEXT");
        if(!columns.Contains("byte_size")) Exec("ALTER TABLE managed_secrets ADD COLUMN byte_size INTEGER");
    }

    private const string SecretColumns = "id,name,project,description,revision,kind,file_name,content_type,byte_size,plain";
    internal List<SecretMetadata> Secrets() => Read($"SELECT {SecretColumns} FROM managed_secrets ORDER BY project,name", row =>
        new SecretMetadata(row.GetString(0),row.GetString(1),row.GetString(2) is { Length:>0 } project ? project : null,
            Optional(row,3),row.GetString(4),row.GetString(5),Optional(row,6),Optional(row,7),row.IsDBNull(8)?null:row.GetInt64(8),row.GetBoolean(9)));

    internal Dictionary<string,byte[]> PlainVariableCiphertexts() =>
        Read("SELECT id,ciphertext FROM managed_secrets WHERE plain=1 AND kind='text'",
            row => (Id:row.GetString(0),Value:(byte[])row.GetValue(1))).ToDictionary(pair=>pair.Id,pair=>pair.Value);

    internal byte[] SecretCiphertext(string id) => Read("SELECT ciphertext FROM managed_secrets WHERE id=$p0",
        row => (byte[])row.GetValue(0),id).SingleOrDefault()
        ?? throw new WorkbenchError("密钥已删除",WorkbenchFailure.NotFound);

    internal void AddSecret(SecretMetadata secret, byte[] ciphertext)
    {
        if (Exec("""
            INSERT INTO managed_secrets(id,name,project,description,revision,ciphertext,kind,file_name,content_type,byte_size,plain)
            VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p9,$p10) ON CONFLICT(project,name) DO NOTHING
            """,secret.Id,secret.Name,secret.ProjectPath??"",secret.Description,secret.Revision,ciphertext,secret.Kind,
            secret.FileName,secret.ContentType,secret.ByteSize,secret.Plain)==0)
            throw new WorkbenchError("此范围已有同名密钥",WorkbenchFailure.Conflict);
    }

    internal void UpdateSecret(SecretMetadata secret,string revision,byte[]? ciphertext)
    {
        if (Exec("""
            UPDATE managed_secrets SET description=$p1,revision=$p2,ciphertext=coalesce($p3,ciphertext),
            file_name=$p5,content_type=$p6,byte_size=$p7 WHERE id=$p0 AND revision=$p4
            """,secret.Id,secret.Description,secret.Revision,ciphertext,revision,secret.FileName,secret.ContentType,secret.ByteSize)!=1)
            throw new WorkbenchError("密钥已修改，请刷新后重试",WorkbenchFailure.Conflict);
    }

    internal void DeleteSecret(string id,string revision)
    {
        if (Exec("DELETE FROM managed_secrets WHERE id=$p0 AND revision=$p1",id,revision)!=1)
            throw new WorkbenchError("密钥已修改或删除，请刷新后重试",WorkbenchFailure.Conflict);
    }

    internal void SaveSecretPermissions(string id,SecretPermissions permissions) => Exec("""
        INSERT INTO secret_permissions VALUES($p0,$p1,$p2)
        ON CONFLICT(window_id) DO UPDATE SET manage=excluded.manage,access=excluded.access
        """,id,permissions.AllowSecretManage,permissions.AllowSecretAccess);
}
