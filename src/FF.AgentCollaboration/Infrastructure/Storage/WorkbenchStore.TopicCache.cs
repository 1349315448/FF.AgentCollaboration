using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializeTopicCache() => Exec("""
        CREATE TABLE IF NOT EXISTS topic_scratch(
            id TEXT PRIMARY KEY, topic TEXT NOT NULL, project TEXT NOT NULL, owner TEXT NOT NULL,
            identity TEXT NOT NULL, seal TEXT
        );
        CREATE INDEX IF NOT EXISTS scratch_topic ON topic_scratch(topic,project);
        """);

    internal List<TopicCacheEntry> ScratchFiles(WorkbenchTopic group) =>
        ReadSnapshot(() => new ScratchRepository(Db).ScratchFiles(group));

    internal void RegisterScratch(WorkbenchTopic group, TopicCacheEntry entry) =>
        Atomic(() => new ScratchRepository(Db).RegisterScratch(group, entry));

    internal void ReleaseScratch(WorkbenchTopic group, TopicCacheEntry entry, string seal) =>
        Atomic(() => new ScratchRepository(Db).ReleaseScratch(group, entry, seal));

    internal HashSet<string> ScratchReferences() =>
        ReadSnapshot(() => new ScratchRepository(Db).ScratchReferences());

    internal void WithScratchLock(Action action) => Atomic(action);

    internal void ForgetScratch(WorkbenchTopic group, TopicCacheEntry entry) =>
        Atomic(() => new ScratchRepository(Db).ForgetScratch(group, entry));

    internal List<TopicCacheEntry> ProjectScratchEntries(string project) =>
        ReadSnapshot(() => new ScratchRepository(Db).ProjectScratchEntries(project));

    internal void ForgetProjectScratch(string project, TopicCacheEntry entry) =>
        Atomic(() => new ScratchRepository(Db).ForgetProjectScratch(project, entry));
}
