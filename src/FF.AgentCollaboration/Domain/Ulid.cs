using System.Security.Cryptography;

namespace FF.AgentCollaboration.Domain;

internal static class Ulid
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private static readonly object Gate = new();
    private static UInt128 last;

    // Serialize the clock read and counter, including a backwards clock adjustment.
    internal static (string Id, DateTimeOffset Time) Next()
    {
        lock (Gate) return Generate(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ref last);
    }

    internal static (string Id, DateTimeOffset Time) Generate(long milliseconds, ref UInt128 previous)
    {
        UInt128 value = (UInt128)milliseconds << 80;
        if (value <= previous)
            value = checked(previous + 1);
        else
        {
            Span<byte> entropy = stackalloc byte[10];
            RandomNumberGenerator.Fill(entropy);
            UInt128 random = 0;
            foreach (byte b in entropy) random = (random << 8) | b;
            value |= random;
        }
        previous = value;
        return (string.Create(26, value, (chars, bits) =>
        {
            for (int i = chars.Length - 1; i >= 0; i--, bits >>= 5)
                chars[i] = Alphabet[(int)(bits & 31)];
        }), DateTimeOffset.FromUnixTimeMilliseconds((long)(value >> 80)));
    }
}
