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
            if (!Verify(value)) return false;
            events.SetLocalLock(false);
            return true;
        }
    }

    // 查看密钥不借用已解锁状态，也不解锁任何设备。两种口令验证共用失败次数。
    internal void RequireCode(string? code)
    {
        lock (gate)
        {
            if (!Configured) throw new WorkbenchError("请先在「设置 → 远程与设备」设置锁屏码",WorkbenchFailure.Conflict);
            if (!Verify(Validate(code)))
                throw new WorkbenchError(retryAfter>DateTimeOffset.UtcNow?"尝试过于频繁，请 30 秒后再试":"锁屏码不正确",WorkbenchFailure.Forbidden);
        }
    }

    private bool Verify(string value)
    {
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
        return true;
    }

    internal void Unlock()
    {
        lock (gate)
        {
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
