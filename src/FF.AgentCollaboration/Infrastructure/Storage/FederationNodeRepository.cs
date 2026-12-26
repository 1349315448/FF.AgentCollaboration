using System.Security.Cryptography;
using FF.AgentCollaboration.Domain;
using Microsoft.Data.Sqlite;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class FederationNodeRepository(StoreSession db)
{
    internal void SetFederationNode(string name, string? ip, string? publicEndpoint = null)
    {
        new SettingRepository(db).SetSetting("node_name", FederationPolicy.Name(name));
        if (ip != null) new SettingRepository(db).SetSetting("node_ip", ip);
        if (publicEndpoint != null) new SettingRepository(db).SetSetting("node_public_endpoint", publicEndpoint);
    }

    internal FederationSummary FederationSummary() => new(
        db.Read($"SELECT {PeerAccessRepository.GrantFields} FROM fed_grant WHERE kind='agent' AND window_id IN (SELECT id FROM windows WHERE closed=0) ORDER BY rowid DESC", PeerAccessRepository.GrantView),
        new RemoteDirectoryRepository(db).RemoteCapsules(), db.Read("SELECT window_id FROM fed_share WHERE window_id IN (SELECT id FROM windows WHERE closed=0)", r => r.GetString(0)),
        new PeerMailRepository(db).RecentPeerMail(), new ReturnContactRepository(db).ReturnContacts(), db.Read("""
            SELECT g.id FROM fed_review_dialog d JOIN fed_grant g ON g.id=d.application
            JOIN windows w ON w.id=g.window_id AND w.closed=0
            WHERE g.kind='agent' AND g.status='pending' ORDER BY d.rowid
            """, r => r.GetString(0)), new PeerAttachmentRepository(db).AttachmentApprovals(), new GroupRosterRepository(db).GroupCollaborations());

    internal bool OpenPeerStream(string id) =>
        db.Exec("UPDATE fed_grant SET streams=streams+1 WHERE id=$p0 AND status='approved' AND streams<2", id) == 1;

    internal void ClosePeerStream(string id) => db.Exec("UPDATE fed_grant SET streams=streams-1 WHERE id=$p0 AND streams>0", id);
}
