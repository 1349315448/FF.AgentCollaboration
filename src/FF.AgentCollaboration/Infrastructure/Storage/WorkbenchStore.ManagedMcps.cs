using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Engines;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializeManagedMcps() => Exec("""
        CREATE TABLE IF NOT EXISTS managed_mcps(
            id TEXT PRIMARY KEY, name TEXT NOT NULL COLLATE NOCASE UNIQUE, transport TEXT NOT NULL,
            command TEXT, args_json TEXT NOT NULL, url TEXT, headers_json TEXT NOT NULL, env_json TEXT NOT NULL,
            scope TEXT NOT NULL, project_path TEXT, engines_json TEXT NOT NULL, enabled INTEGER NOT NULL,
            created_at TEXT NOT NULL, updated_at TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS mcp_restart(window_id TEXT PRIMARY KEY, revision INTEGER NOT NULL);
        """);

    internal List<ManagedMcp> ManagedMcps() =>
        ReadSnapshot(() => new McpRepository(Db).ManagedMcps());

    internal void PublishManagedMcpIndex()
    {
        string directory = Plugins.PluginLayout.Under(DataDirectory, "mcp");
        TopicArchive.CheckPath(directory);
        StorageDirectories.CreatePrivateDirectory(directory);
        // 可查阅的插件清单只包含元数据。连接参数、凭据和可执行命令仍由数据库管理。
        var entries = ManagedMcps().Select(mcp => new
        {
            mcp.Id, mcp.Name, mcp.Transport, mcp.Enabled, mcp.Scope, mcp.ProjectPath, mcp.Engines
        });
        TopicArchive.Publish(Path.Combine(directory, "managed.json"), JsonSerializer.Serialize(entries), overwrite: true);
    }

    internal List<ManagedMcp> SaveMcps(IReadOnlyList<ManagedMcp> inputs, string? editId = null) =>
        Atomic(() =>
        {
            var saved = new McpRepository(Db).SaveMcps(inputs, editId);
            PublishManagedMcpIndex();
            return saved;
        });

    internal void DeleteMcp(string id, string? revision) =>
        Atomic(() =>
        {
            new McpRepository(Db).DeleteMcp(id, revision);
            PublishManagedMcpIndex();
        });

    internal void MarkSecretMcpChange(string id) =>
        Atomic(() => new McpRepository(Db).MarkSecretMcpChange(id));

    internal Dictionary<string,long> McpRevisions() =>
        ReadSnapshot(() => new McpRepository(Db).McpRevisions());

    internal void AppliedMcps(string window,long revision) =>
        Atomic(() => new McpRepository(Db).AppliedMcps(window, revision));
}
