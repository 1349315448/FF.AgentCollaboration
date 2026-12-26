using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Storage;

namespace FF.AgentCollaboration.Application;

internal sealed partial class Workbench
{
    internal GroupRoster WithPeerActivity(WorkbenchStore state, GroupRoster roster)
    {
        if (!roster.Active || !roster.Members.Any(member => member.Online)) return roster;
        var tasks = state.WorkingTaskActivity(topic: roster.Topic);
        return roster with
        {
            Members = roster.Members.Select(member => member with
            {
                Activity = member.Online ? SharedActivity(member.Id, tasks.GetValueOrDefault(member.Id)) : null
            }).ToArray()
        };
    }

    internal PeerSession WithPeerActivity(WorkbenchStore state, PeerSession session)
    {
        if (session.Status != "approved" || !session.Online) return session;
        var tasks = state.WorkingTaskActivity(window: session.WindowId);
        return session with { Activity = SharedActivity(session.WindowId, tasks.GetValueOrDefault(session.WindowId)) };
    }

    private string? SharedActivity(string window, (string? GrantHash, long ReportedAt) task)
    {
        var observed = runtime.ObserveActivity(window);
        var view = events.WindowActivity.View(window, observed, task);
        return PeerActivity.Normalize(observed.Online, view.BackgroundWorking ? "working" : view.Activity);
    }
}
