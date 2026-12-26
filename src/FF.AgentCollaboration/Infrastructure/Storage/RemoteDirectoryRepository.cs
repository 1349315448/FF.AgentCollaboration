using System.Text.Json;
using System.Text;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class RemoteDirectoryRepository(StoreSession db)
{
    internal IEnumerable<RemoteCapsule> RemoteRecipients(string topic,string caller) =>
        RemoteCapsules().Where(r => r.TopicId == topic && r.Status == "approved" && !r.DeniedAgentIds.Contains(caller));

    internal void RequireRemoteResume(string id, string topic, string provider, string window, string pin)
    {
        var existing = Remote(WorkbenchInput.Id(id));
        if (existing?.Status != "approved" || existing.Provider != provider || existing.WindowId != window ||
            !db.Read("SELECT 1 FROM fed_remote_topic WHERE remote=$p0 AND topic=$p1", _ => true, id, topic).Any())
            throw new WorkbenchError("请贴入同一个外部 Agent 的新分享链接", WorkbenchFailure.Conflict);
        if (!string.Equals(existing.Pin, pin, StringComparison.OrdinalIgnoreCase))
            throw new FederationException(409, "certificate_changed");
    }

    internal List<string> ActiveRemotes() => db.Read("SELECT id FROM fed_remote WHERE status IN ('applying','pending','approved') AND (contacts_published=1 OR id IN (SELECT remote FROM fed_remote_topic))", r => r.GetString(0));

    internal RemoteConnection? Remote(string id,bool includeWithdrawal=false) => db.Read("""
        SELECT id,window_id,endpoint,pin,provider,share,claim,token,status,purpose,cursor,NOT EXISTS(SELECT 1 FROM fed_remote_topic WHERE remote=$p0)
        FROM fed_remote WHERE id=$p0 AND (EXISTS(SELECT 1 FROM fed_remote_topic WHERE remote=$p0) OR ($p1 AND contacts_published=1))
        """, r => new RemoteConnection(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
        Optional(r, 5), r.GetString(6), Optional(r, 7), r.GetString(8), r.GetString(9), r.GetInt64(10),r.GetBoolean(11)), id,includeWithdrawal).SingleOrDefault();

    internal List<RemoteCapsule> RemoteCapsules() => db.Read("""
        SELECT r.id,t.topic,r.provider,r.name,r.agent,r.status,r.online,r.connected,r.last_reply,r.error,r.quota_snapshot,b.agent,
            (SELECT json_group_array(d.agent) FROM fed_remote_denial d WHERE d.remote=r.id),
            EXISTS(SELECT 1 FROM team_remote_members m WHERE m.remote_id=r.id AND m.topic_id=t.topic),r.group_name,r.engine,r.activity
        FROM fed_remote r JOIN fed_remote_topic t ON t.remote=r.id LEFT JOIN fed_contact_binding b ON b.remote=r.id AND b.topic=t.topic ORDER BY r.rowid
        """, r => new RemoteCapsule(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
        r.GetBoolean(6), r.GetBoolean(7), Optional(r, 8), Optional(r, 9),
        r.GetString(5) == "approved" && !r.IsDBNull(10) ? JsonSerializer.Deserialize<PeerQuota>(r.GetString(10)) : null, Optional(r,11),
        JsonSerializer.Deserialize<string[]>(r.GetString(12))!,r.GetBoolean(13),Optional(r,14),Optional(r,15),
        PeerActivity.Normalize(r.GetString(5)=="approved" && r.GetBoolean(6) && r.GetBoolean(7),Optional(r,16))));

    internal string? ManualContactAgent(string remote, string? topic) => db.Read("""
        SELECT b.agent FROM fed_remote_topic t LEFT JOIN fed_contact_binding b ON b.remote=t.remote AND b.topic=t.topic
        WHERE t.remote=$p0 AND ($p1 IS NULL OR t.topic=$p1) ORDER BY t.rowid LIMIT 1
        """, r=>Optional(r,0),remote,topic).SingleOrDefault();
}
