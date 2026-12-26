using System.Security.Cryptography;
using FF.AgentCollaboration.Domain;
using Microsoft.Data.Sqlite;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class SettingRepository(StoreSession db)
{
    internal string? Setting(string key) => db.Read("SELECT value FROM settings WHERE key=$p0", r => r.GetString(0), key).SingleOrDefault();

    internal void SetSetting(string key, string value) =>
        db.Exec("INSERT INTO settings VALUES($p0,$p1) ON CONFLICT(key) DO UPDATE SET value=excluded.value", key, value);
}
