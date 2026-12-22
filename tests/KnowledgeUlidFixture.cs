using FF.AgentCollaboration.Domain;

const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
UInt128 state = 0;
string previous = "";
foreach (long clock in new long[] { 1766400000000, 1766400000001, 1766399999999 })
{
    for (int i = 0; i < 10000; i++)
    {
        var (id, time) = Ulid.Generate(clock, ref state);
        if (id.Length != 26 || id[0] > '7' || !id.All(alphabet.Contains) ||
            string.CompareOrdinal(previous, id) >= 0)
            throw new Exception("Invalid or unordered ULID");
        long decoded = id[..10].Aggregate(0L, (n, c) => n * 32 + alphabet.IndexOf(c));
        if (decoded != time.ToUnixTimeMilliseconds() || decoded < clock)
            throw new Exception("Timestamp mismatch");
        previous = id;
    }
}
if (Enumerable.Range(0, 10000).AsParallel().Select(_ => Ulid.Next().Id).Distinct().Count() != 10000)
    throw new Exception("Concurrent collision");
Console.WriteLine("PASS Crockford, time decoding, monotonic 30000 including same ms and clock rollback, parallel 10000");
