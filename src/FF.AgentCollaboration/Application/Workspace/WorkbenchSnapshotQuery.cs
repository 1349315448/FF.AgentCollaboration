using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Application;

internal static class WorkbenchSnapshotQuery
{
    private static readonly string BuildVersion =
        ((System.Reflection.AssemblyInformationalVersionAttribute?)Attribute.GetCustomAttribute(
            typeof(Workbench).Assembly,typeof(System.Reflection.AssemblyInformationalVersionAttribute)))?
            .InformationalVersion.Split('+')[0] ?? typeof(Workbench).Assembly.GetName().Version!.ToString(3);

    internal delegate WindowView WindowProjection(AgentWindow agent, IReadOnlyList<InboxItem> inbox,
        bool canMerge, bool pendingMcp, string? continuation, (string GrantHash,long ReportedAt) task, int unsettledDeliveries = 0);

    internal static WorkbenchView Read(string root,string? topicId,int recent,
        Func<Dictionary<string,string>> presence,WindowProjection project,bool alerts=false)
    {
        using var state = new WorkbenchStore(root);
        var pendingMcps = state.McpRevisions();
        var continuations = state.SessionContinuations().ToDictionary(job=>job.Window,job=>job.Stage);
        var unsettled = continuations.Where(pair=>pair.Value=="queued")
            .ToDictionary(pair=>pair.Key,pair=>state.UnsettledDeliveryCount(pair.Key));
        var workingTasks = state.WorkingTaskActivity();
        var inboxes = state.SnapshotInboxes();
        var windows = inboxes.Agents.Select(agent => project(agent,inboxes.Items.GetValueOrDefault(agent.Id) ?? [],
            inboxes.Mergeable.Contains(agent.Id),pendingMcps.ContainsKey(agent.Id),
            continuations.GetValueOrDefault(agent.Id),workingTasks.GetValueOrDefault(agent.Id),
            unsettled.GetValueOrDefault(agent.Id))).ToArray();
        var byTopic = windows.ToLookup(w => w.Agent.TopicId);
        var schedules = state.ScheduleCounts();
        var topics = state.Topics().Select(topic =>
        {
            var members = byTopic[topic.Id];
            // 开机中不并入工作：话题先反映进行中与需要处理，其次是正在查看信息与成员正在启动。
            string activity = topic.Status == "finished" ? "finished" :
                members.Any(w => w.Activity == "working" || w.BackgroundWorking) ? "working" :
                members.Any(w => w.Activity == "waiting" || w.Inbox.Any(i => i.State is "pending" or "delivery_uncertain")) ? "waiting" :
                members.Any(w => w.Activity == "reading") ? "reading" :
                members.Any(w => w.Activity == "starting") ? "starting" : "idle";
            return topic with { Activity = activity, EnabledScheduleCount = schedules.GetValueOrDefault(topic.Id) };
        }).ToArray();
        var (current, projects) = state.ProjectList(topics.Select(t => t.Project).Concat(windows.Select(w => w.Agent.Project)));
        if (topicId != null && !topics.Any(topic => topic.Id == topicId)) topicId = null;
        return new(current, projects, topics, windows, topicId, topicId == null ? [] : state.Timeline(topicId, recent),
            state.MentionShortcut(), state.RecentHandoffs(), state.FederationSummary() with { Presence=presence() },
            projects.Distinct(ProjectFolders.Comparer).ToDictionary(path => path, state.KnowledgeMode, ProjectFolders.Comparer),
            state.PendingTeamProposals(), state.GroupPairs(), BuildVersion, alerts ? state.WorkbenchAlerts() : null);
    }

}
