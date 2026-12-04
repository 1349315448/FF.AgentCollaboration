using System.Security.Cryptography;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Application;

internal sealed class PrivacyLock(WorkbenchStartup startup, WorkbenchEvents events)
{
    private const string CodeKey = "workbench_privacy_code";
    private const int Iterations = 210_000;
    private readonly Lock gate = new();
    private int failures;
    private DateTimeOffset retryAfter;

    internal bool Configured
    {
        get { using var db = new WorkbenchStore(startup.Root); return db.Setting(CodeKey) != null; }
    }

    internal void SetCode(string? code)
    {
        string value = Validate(code);
        byte[] salt = RandomNumberGenerator.GetBytes(24);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(value,salt,Iterations,HashAlgorithmName.SHA256,32);
        using var db = new WorkbenchStore(startup.Root);
        db.SetSetting(CodeKey,Convert.ToHexString(salt) + "." + Convert.ToHexString(hash));
        lock (gate) { failures = 0; retryAfter = default; }
    }

    internal void LockForRemote()
    {
        if (Configured) events.SetLocalLock(true);
    }

    internal bool UnlockWithCode(string? code)
    {
        string value = Validate(code);
        lock (gate)
        {
            if (!events.LocalLocked) return true;
            if (retryAfter > DateTimeOffset.UtcNow) return false;
            using var db = new WorkbenchStore(startup.Root);
            var stored = db.Setting(CodeKey)?.Split('.');
            if (stored is not { Length: 2 }) return false;
            var expected = Convert.FromHexString(stored[1]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(value,Convert.FromHexString(stored[0]),Iterations,HashAlgorithmName.SHA256,32);
            if (!CryptographicOperations.FixedTimeEquals(expected, actual))
            {
                if (++failures >= 5) { failures = 0; retryAfter = DateTimeOffset.UtcNow.AddSeconds(30); }
                return false;
            }
            failures = 0;
            retryAfter = default;
            events.SetLocalLock(false);
            return true;
        }
    }

    internal void Unlock()
    {
        lock (gate)
        {
            failures = 0;
            retryAfter = default;
            events.SetLocalLock(false);
        }
    }

    private static string Validate(string? code)
    {
        if (code is not { Length: >= 4 and <= 32 } || code.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch)))
            throw new WorkbenchError("锁屏码须为 4–32 个非空白字符");
        return code;
    }
}
