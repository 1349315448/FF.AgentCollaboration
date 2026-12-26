using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    internal Dictionary<string, (string GrantHash, long ReportedAt)> WorkingTaskActivity(string? topic = null, string? window = null) =>
        ReadSnapshot(() => new TaskReceiptRepository(Db).WorkingTaskActivity(topic, window));

    private TaskReceiptRepository.ReceivedTask ReceivedTaskFor(string window, string reference) =>
        ReadSnapshot(() => new TaskReceiptRepository(Db).ReceivedTaskFor(window, reference));

    internal string ReportTask(string grant, string reference, string status) =>
        Atomic(() => new TaskReceiptRepository(Db).ReportTask(grant, reference, status));

    private void RecordTaskReply(TaskReceiptRepository.ReceivedTask task, bool final) =>
        Atomic(() => new TaskReceiptRepository(Db).RecordTaskReply(task, final));
}
