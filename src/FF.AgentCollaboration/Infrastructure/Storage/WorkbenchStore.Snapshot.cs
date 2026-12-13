using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    // A snapshot only predicts availability. The actual claim rechecks authorization in its transaction.
    private sealed class BatchSnapshot(WorkbenchStore store,List<AgentWindow> agents, Dictionary<string,List<InboxItem>> items)
    {
        internal Dictionary<string,List<InboxItem>> Items => items;
        internal readonly HashSet<string> Blocked = [];
        internal readonly HashSet<string> Compatible = [];
        internal readonly Dictionary<string,(string Link,string? Sender)> Peers = [];
        private readonly Dictionary<string,(GroupLink Binding,GroupRoster Roster)> groups = [];

        internal bool AllowsPeer(InboxItem item)
        {
            if (!Peers.TryGetValue(item.Id,out var peer)) return true;
            if (!groups.TryGetValue(peer.Link,out var pair))
            {
                var binding = store.Group(peer.Link);
                pair = (binding,store.LocalGroupRoster(binding,store.Grant(peer.Link),agents));
                groups.Add(peer.Link,pair);
            }
            return GroupTerminalAllowed(item,peer.Sender,pair.Binding,pair.Roster);
        }
    }

    internal (List<AgentWindow> Agents,Dictionary<string,List<InboxItem>> Items,HashSet<string> Mergeable)
        SnapshotInboxes() => ReadSnapshot(() =>
    {
        var agents = Windows();
        var rows = Read($"""
            SELECT {InboxColumns} FROM inbox
            WHERE state IN ('pending','writing','delivery_uncertain') AND acknowledged=0
              AND target IN (SELECT id FROM windows WHERE closed=0)
            ORDER BY rowid
            """,ReadInboxItem());
        var items = rows.GroupBy(item=>item.Target).ToDictionary(group=>group.Key,group=>group.ToList());
        var candidates = agents.Where(w=>w.Online && w.AutoReceive && !w.DedicatedReadOnly &&
            items.GetValueOrDefault(w.Id)?.Count>1).ToDictionary(w=>w.Id);
        HashSet<string> mergeable = [];
        if (candidates.Count==0) return (agents,items,mergeable);

        var batch = new BatchSnapshot(this,agents,items);
        var flags = Read("""
            SELECT i.id,
                EXISTS(SELECT 1 FROM session_continuation j WHERE j.id=i.id AND j.stage='handoff') OR
                EXISTS(SELECT 1 FROM session_continuation j WHERE j.window_id=i.target AND
                    (j.stage='starting' OR j.stage='handoff' AND j.id!=i.id AND NOT EXISTS(
                        SELECT 1 FROM inbox handoff WHERE handoff.id=j.id AND handoff.state='delivered'))),
                w.engine<>'dsh' AND coalesce(w.active_terminal_mode,'native')<>'platform'
                  AND (w.engine='codebuddy' OR (w.channel_confirmed=0 AND i.native_offered_at<=unixepoch()-15)),
                m.link,m.sender
            FROM inbox i JOIN windows w ON w.id=i.target
            LEFT JOIN fed_group_mail m ON i.source='peer-mailbox' AND m.inbox=i.id AND m.incoming=1
            WHERE i.state='pending' AND i.acknowledged=0 AND w.online=1 AND w.closed=0
            """,r=>(Id:r.GetString(0),Blocked:r.GetBoolean(1),Compatible:!r.IsDBNull(2) && r.GetBoolean(2),
                Link:Optional(r,3),Sender:Optional(r,4)));
        foreach(var flag in flags)
        {
            if(flag.Blocked) batch.Blocked.Add(flag.Id);
            if(flag.Compatible) batch.Compatible.Add(flag.Id);
            if(flag.Link!=null) batch.Peers.Add(flag.Id,(flag.Link,flag.Sender));
        }
        foreach(var head in Automatic())
            if(candidates.TryGetValue(head.Target,out var window) &&
                PendingBatch(window,head,window.PlatformInbox,true,batch).IsBatch)
                mergeable.Add(head.Target);
        return (agents,items,mergeable);
    });
}
