using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal readonly record struct WorkbenchCacheTotals(int Files, int Directories, long Bytes, int Skipped);

internal sealed partial class WorkbenchStore
{
    internal WorkbenchCacheTotals CacheStats() => ReadSnapshot(() => new CacheRepository(Db).ScanCache(remove: false));

    // 核对引用与清理持有同一写锁，其他连接不能在检查后再提交新引用。
    internal WorkbenchCacheTotals CleanCache() => Atomic(() => new CacheRepository(Db).ScanCache(remove: true));
}
