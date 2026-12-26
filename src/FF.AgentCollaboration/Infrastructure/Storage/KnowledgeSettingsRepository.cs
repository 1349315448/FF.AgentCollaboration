using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class KnowledgeSettingsRepository(StoreSession db)
{
    internal static string KnowledgeModeKey(string project) =>
        "knowledge_mode:" + (OperatingSystem.IsWindows() ? project.ToUpperInvariant() : project);

    internal string KnowledgeMode(string project) =>
        db.Read("SELECT value FROM settings WHERE key=$p0", row => row.GetString(0), KnowledgeModeKey(project)).SingleOrDefault()
        ?? "disabled";

    internal List<(string Id, string Name, string TopicId, string Project)> KnowledgeMembers() =>
        db.Read("SELECT id,name,topic_id,project FROM windows", row => (row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3)));

    internal void SaveMode(string project, string mode) =>
        db.Exec("""
            INSERT INTO settings(key,value) VALUES($p0,$p1)
            ON CONFLICT(key) DO UPDATE SET value=excluded.value
            """, KnowledgeModeKey(project), mode);
}
