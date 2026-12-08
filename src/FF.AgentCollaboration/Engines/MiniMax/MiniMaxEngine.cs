using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Engines;

internal sealed class MiniMaxEngine(string cwd) : Engine
{
    internal const string Id = "minimax";
    internal const string Command = "mcode";

    internal override bool SupportsDedicatedReader => false;
    internal override EngineCapabilities Capabilities => new("运行模式",
        [new("default", "默认"), new("plan", "计划")], ["new", "resume", "fork", "archive", "restore"],
        NativeArchive: false, Efforts: false);

    internal override bool ValidSessionId(string id) =>
        id.StartsWith("mvs_", StringComparison.Ordinal) && Guid.TryParseExact(id.AsSpan(4), "N", out _);

    internal override async Task<EngineAccount> Account(CancellationToken ct)
    {
        using var driver = await StandardAcpDriver.Open(Id, cwd, null, ct);
        try
        {
            var result = await driver.Request("session/list", new { cwd }, ct);
            return new(result["sessions"] is JsonArray ? "configured" : "unknown");
        }
        catch (EngineRpcError error) when (error.Code == -32000 &&
            error.RemoteMessage.StartsWith("Authentication required", StringComparison.OrdinalIgnoreCase))
        {
            return new("signed-out");
        }
    }

    internal override Task<IReadOnlyList<ModelChoice>> ListModels(CancellationToken ct) =>
        StandardAcpDriver.ListModels(Id, cwd, ct);

    internal override async Task<IReadOnlyList<HistorySession>> ListSessions(CancellationToken ct, bool archived)
    {
        using var driver = await StandardAcpDriver.Open(Id, cwd, null, ct);
        var sessions = new List<HistorySession>();
        var cursors = new HashSet<string>();
        string? cursor = null;
        do
        {
            var page = await driver.Request("session/list",
                cursor == null ? (object)new { cwd } : new { cwd, cursor }, ct);
            foreach (var item in page["sessions"] as JsonArray ?? [])
            {
                if ((string?)item?["sessionId"] is not { } id || !ValidSessionId(id)) continue;
                sessions.Add(new(id, (string?)item?["title"] ?? id, (string?)item?["cwd"] ?? cwd, (string?)item?["updatedAt"]));
            }
            cursor = (string?)page["nextCursor"];
        } while (!string.IsNullOrEmpty(cursor) && cursors.Add(cursor));
        return sessions.DistinctBy(session => session.Id).ToArray();
    }

    internal override async Task<string> NewSession(string title, string? model, string? source, CancellationToken ct)
    {
        using var driver = await StandardAcpDriver.Open(Id, cwd, null, ct);
        var created = source == null
            ? await driver.Request("session/new", new { cwd, mcpServers = Array.Empty<object>() }, ct)
            : await driver.Request("session/fork", new { cwd, sessionId = source, mcpServers = Array.Empty<object>() }, ct);
        if ((string?)created["sessionId"] is not { } id || !ValidSessionId(id))
            throw new WorkbenchError("MiniMax Code 返回了无效会话编号", WorkbenchFailure.Unavailable);
        await driver.Request("session/close", new { sessionId = id }, ct);
        return id;
    }

    internal override Task<EngineQuota> ReadQuota(CancellationToken ct) => Task.FromResult(
        new EngineQuota(false, "MiniMax Code 的订阅用量可在厂商终端查看。", CheckedAt: DateTimeOffset.UtcNow)
        { Status = "unsupported" });

    internal override Task ChangeHistory(string id, string action, CancellationToken ct) =>
        throw new WorkbenchError("MiniMax Code 未开放原生会话归档接口");

    internal override List<string> NativeArguments(AgentWindow window, EngineMcp mcp, string? newTitle, string? forkSource) =>
        throw new WorkbenchError("MiniMax Code 在工作台使用 ACP 平台终端");
}
