namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    internal string KnowledgeMode(string project) =>
        ReadSnapshot(() => new KnowledgeSettingsRepository(Db).KnowledgeMode(project));

    internal List<(string Id, string Name, string TopicId, string Project)> KnowledgeMembers() =>
        ReadSnapshot(() => new KnowledgeSettingsRepository(Db).KnowledgeMembers());

    internal void ConfigureKnowledgeMode(string project, string mode, bool register, Action prepare) => Atomic(() =>
    {
        if (register) SaveProject(project);
        else RegisteredProject(project);
        prepare();
        new KnowledgeSettingsRepository(Db).SaveMode(project, mode);
    });

    // 与换组长/关闭窗格使用同一个状态库事务，提交文件前的授权不能被并发撤销跳过。
    internal T WithKnowledgeWriteAuthorization<T>(Func<T> write) => Atomic(write);
}
