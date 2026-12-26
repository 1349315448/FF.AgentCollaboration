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

    internal List<SecretMetadata> Secrets() =>
        ReadSnapshot(() => new SecretRepository(Db).Secrets());

    internal Dictionary<string,byte[]> PlainVariableCiphertexts() =>
        ReadSnapshot(() => new SecretRepository(Db).PlainVariableCiphertexts());

    internal byte[] SecretCiphertext(string id) =>
        ReadSnapshot(() => new SecretRepository(Db).SecretCiphertext(id));

    internal void AddSecret(SecretMetadata secret, byte[] ciphertext) =>
        Atomic(() => new SecretRepository(Db).AddSecret(secret, ciphertext));

    internal void UpdateSecret(SecretMetadata secret,string revision,byte[]? ciphertext) =>
        Atomic(() => new SecretRepository(Db).UpdateSecret(secret, revision, ciphertext));

    internal void DeleteSecret(string id,string revision) =>
        Atomic(() => new SecretRepository(Db).DeleteSecret(id, revision));

    internal void SaveSecretPermissions(string id,SecretPermissions permissions) =>
        Atomic(() => new SecretRepository(Db).SaveSecretPermissions(id, permissions));
}
