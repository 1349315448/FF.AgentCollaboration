using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using Microsoft.Data.Sqlite;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class PeerAccessRepository(StoreSession db)
{
    internal FederationNode FederationNode() => new(new SettingRepository(db).Setting("node_id")!, new SettingRepository(db).Setting("node_name"), new SettingRepository(db).Setting("node_ip"), new SettingRepository(db).Setting("node_public_endpoint"));

    internal (string Token, string Permission)? Share(string id) =>
        db.Read("SELECT token,permission FROM fed_share WHERE window_id=$p0", r => ((string, string)?)(r.GetString(0), r.GetString(1)), id).SingleOrDefault();

    internal const string GrantFields = """
        id,window_id,node,name,ip,purpose,status,permission,quota,quota_limit,paused,upload,total,hour,hourly,day,daily,last_received,blocked,streams,command_authorized
        """;

    internal static PeerGrant GrantView(SqliteDataReader r)
    {
        string mode = r.GetString(8);
        var period = FederationPolicy.Period(mode, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        long used = mode switch
        {
            "hourly" => r.GetInt64(13) == period.Start ? r.GetInt64(14) : 0,
            "daily" => r.GetInt64(15) == period.Start ? r.GetInt64(16) : 0,
            _ => r.GetInt64(12)
        };
        return new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
            r.GetString(6), r.GetString(7), mode, r.IsDBNull(9) ? null : r.GetInt32(9), r.GetBoolean(10), r.GetBoolean(11),
            used, period.End, r.IsDBNull(17) ? null : r.GetInt64(17), r.GetInt64(18), r.GetInt64(19) > 0 && r.GetString(6) == "approved",
            r.GetBoolean(20) && r.GetString(6) == "approved");
    }

    internal PeerGrant Grant(string id) => db.Read($"SELECT {GrantFields} FROM fed_grant WHERE id=$p0", GrantView, id).SingleOrDefault()
        ?? throw new FederationException(403, "invalid_grant");

    internal PeerSession Session(string id, string? token = null)
    {
        var grant = Grant(id);
        var node = FederationNode();
        if (grant.Status is "rejected" or "revoked")
            return new(id, grant.Status, node.NodeId, "", "", false, grant.WindowId);
        var window = new WindowRepository(db).Window(grant.WindowId);
        return new(id, grant.Status, node.NodeId, node.NodeName!, window.Name, grant.Status == "approved" && window.Online, grant.WindowId, token,
            grant.Status == "approved" ? PeerQuota.From(grant) : null,grant.Status=="approved"?new TopicRepository(db).Topic(window.TopicId).Name:null,
            grant.Status=="approved"?window.Engine:null);
    }

    internal string AuthorizePeer(string token, string node) => db.Read("""
        SELECT g.id FROM fed_grant g JOIN fed_share s ON s.window_id=g.window_id
        JOIN windows w ON w.id=g.window_id AND w.closed=0
        JOIN topics t ON t.id=w.topic_id AND t.leader_window_id=w.id AND t.status='active'
        WHERE g.token_hash=$p0 AND g.node=$p1 AND g.status='approved' AND g.kind='agent'
        """, r => r.GetString(0), WindowRepository.Hash(token), node).SingleOrDefault() ?? throw new FederationException(403, "invalid_grant");

    internal PeerSession PeerStatus(string token, string node) => Session(AuthorizePeer(token, node));

    internal List<PeerEvent> PeerEvents(string grant, long after, bool acceptsContacts, bool acceptsRemoval, bool acceptsHumanChat) => db.Read("""
        SELECT e.seq,e.kind,e.request_id,e.body,d.file_id,f.name,e.final_reply,h.chat_to,e.reply_policy FROM fed_event e
        LEFT JOIN fed_reply_doc d ON e.kind='reply' AND d.grant_id=e.grant_id AND d.event_id=e.id LEFT JOIN fed_file f ON f.id=d.file_id
        LEFT JOIN fed_chat_outbox h ON e.kind='human-chat' AND h.id=e.id AND h.remote=e.grant_id AND h.direction='event'
        WHERE e.grant_id=$p0 AND e.seq>$p1 AND ($p2 OR e.kind!='contact') AND ($p3 OR e.kind!='contact-removed')
        AND ($p4 OR e.kind!='human-chat') ORDER BY e.seq LIMIT 32
        """, r => new PeerEvent(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), Optional(r, 4), Optional(r, 5),
            r.IsDBNull(6) ? null : r.GetBoolean(6),Optional(r,7),Optional(r,8)), grant, after, acceptsContacts, acceptsRemoval, acceptsHumanChat);

    internal bool DedicatedReader(string window) => new SettingRepository(db).Setting("peer_reader." + window) == "1";
}
