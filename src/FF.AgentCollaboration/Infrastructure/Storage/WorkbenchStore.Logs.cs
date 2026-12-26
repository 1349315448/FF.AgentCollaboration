using System.Globalization;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    internal int LogCount() =>
        ReadSnapshot(() => new HistoryCleanupRepository(Db).LogCount());

    internal object CleanLogs(int? days) =>
        Atomic(() => new HistoryCleanupRepository(Db).CleanLogs(days));
}
