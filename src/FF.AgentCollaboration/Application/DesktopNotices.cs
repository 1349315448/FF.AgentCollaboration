using System.Text.Json.Nodes;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Application;

// Only these categories can cross the desktop pipe. No message bodies, paths or tool arguments.
internal enum DesktopNotice { Approval, Interrupted, Completed }
internal static class DesktopNotices
{
    internal static event Action<DesktopNotice>? Raised;
    internal static void Raise(DesktopNotice notice) => Raised?.Invoke(notice);
    internal static bool CompletesTask(string name,JsonNode input) =>
        name==CollaborationTools.ReportTask && (string?)input["status"]=="completed" ||
        name==CollaborationTools.Send && input["replyTo"]!=null && (bool?)input["finalReply"]!=false;
}
