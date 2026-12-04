using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class ProtectedJsonSetting<T>(IDataProtectionProvider protection,string purpose,string key) where T : class
{
    private readonly IDataProtector protector = protection.CreateProtector(purpose);

    internal (T? Value,bool ReadError) Read(WorkbenchStore db)
    {
        var encrypted = db.Setting(key);
        if (encrypted == null) return (null,false);
        try { return (JsonSerializer.Deserialize<T>(protector.Unprotect(encrypted)),false); }
        catch (Exception error) when (error is CryptographicException or JsonException)
        { return (null,true); }
    }

    internal void Save(WorkbenchStore db,T value) =>
        db.SetSetting(key,protector.Protect(JsonSerializer.Serialize(value)));
}
