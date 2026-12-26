using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    // 节点、分享口令、审批、文件和投递记录分别保存；只有成功扣额的消息能进入终端队列。
    private void InitializeFederation()
    {
        Exec("""
            INSERT OR IGNORE INTO settings VALUES('node_id',lower(hex(randomblob(16))));
            CREATE TABLE IF NOT EXISTS fed_share(window_id TEXT PRIMARY KEY, token TEXT NOT NULL UNIQUE, permission TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS fed_review_dialog(application TEXT PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS fed_send_file(id TEXT PRIMARY KEY, dispatch TEXT NOT NULL, name TEXT NOT NULL, content BLOB NOT NULL);
            CREATE INDEX IF NOT EXISTS fed_send_file_dispatch ON fed_send_file(dispatch);
            CREATE TABLE IF NOT EXISTS fed_attachment(dispatch TEXT NOT NULL, file TEXT NOT NULL, original TEXT NOT NULL, local TEXT NOT NULL,
                PRIMARY KEY(dispatch,file));
            CREATE INDEX IF NOT EXISTS fed_attachment_local ON fed_attachment(local);
            CREATE TABLE IF NOT EXISTS fed_attachment_right(window TEXT PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS fed_grant(
                id TEXT PRIMARY KEY, window_id TEXT NOT NULL, node TEXT NOT NULL, name TEXT NOT NULL, ip TEXT NOT NULL,
                purpose TEXT NOT NULL, status TEXT NOT NULL, claim_hash TEXT NOT NULL UNIQUE, salt TEXT, token_hash TEXT UNIQUE,
                permission TEXT NOT NULL DEFAULT 'read_only', quota TEXT NOT NULL DEFAULT 'daily', quota_limit INTEGER DEFAULT 20,
                paused INTEGER NOT NULL DEFAULT 0, upload INTEGER NOT NULL DEFAULT 1,
                total INTEGER NOT NULL DEFAULT 0, hour INTEGER NOT NULL DEFAULT 0, hourly INTEGER NOT NULL DEFAULT 0,
                day INTEGER NOT NULL DEFAULT 0, daily INTEGER NOT NULL DEFAULT 0, last_received INTEGER, blocked INTEGER NOT NULL DEFAULT 0,
                streams INTEGER NOT NULL DEFAULT 0);
            CREATE UNIQUE INDEX IF NOT EXISTS fed_open_peer ON fed_grant(window_id,node) WHERE status IN ('pending','approved');
            CREATE TABLE IF NOT EXISTS fed_request(grant_id TEXT NOT NULL, id TEXT NOT NULL, body TEXT NOT NULL, permission TEXT NOT NULL,
                PRIMARY KEY(grant_id,id));
            CREATE TABLE IF NOT EXISTS fed_event(seq INTEGER PRIMARY KEY, grant_id TEXT NOT NULL, id TEXT NOT NULL,
                kind TEXT NOT NULL, request_id TEXT NOT NULL, body TEXT NOT NULL, UNIQUE(grant_id,kind,id));
            CREATE INDEX IF NOT EXISTS fed_stream ON fed_event(grant_id,seq);
            CREATE TABLE IF NOT EXISTS fed_remote(id TEXT PRIMARY KEY, window_id TEXT NOT NULL, endpoint TEXT NOT NULL,
                pin TEXT NOT NULL, provider TEXT NOT NULL, share TEXT, claim TEXT NOT NULL, token TEXT, purpose TEXT NOT NULL,
                name TEXT NOT NULL, agent TEXT NOT NULL, status TEXT NOT NULL, online INTEGER NOT NULL DEFAULT 0,
                connected INTEGER NOT NULL DEFAULT 0, cursor INTEGER NOT NULL DEFAULT 0, last_reply TEXT, error TEXT);
            CREATE TABLE IF NOT EXISTS fed_remote_topic(remote TEXT NOT NULL,topic TEXT NOT NULL,PRIMARY KEY(remote,topic));
            CREATE TABLE IF NOT EXISTS fed_contact_binding(remote TEXT NOT NULL,topic TEXT NOT NULL,agent TEXT NOT NULL,
                key TEXT NOT NULL UNIQUE,PRIMARY KEY(remote,topic));
            CREATE TABLE IF NOT EXISTS fed_return_contact(id TEXT PRIMARY KEY,grant_id TEXT NOT NULL,key TEXT NOT NULL,
                name TEXT NOT NULL,online INTEGER NOT NULL, UNIQUE(grant_id,key));
            CREATE TABLE IF NOT EXISTS fed_denied_sender(grant_id TEXT NOT NULL,sender TEXT NOT NULL,PRIMARY KEY(grant_id,sender));
            CREATE TABLE IF NOT EXISTS fed_remote_denial(remote TEXT NOT NULL,agent TEXT NOT NULL,PRIMARY KEY(remote,agent));
            CREATE TABLE IF NOT EXISTS fed_received(remote TEXT NOT NULL, seq INTEGER NOT NULL, kind TEXT NOT NULL,
                request_id TEXT NOT NULL, body TEXT NOT NULL, PRIMARY KEY(remote,seq));
            CREATE TABLE IF NOT EXISTS fed_file(id TEXT PRIMARY KEY,owner TEXT NOT NULL,node TEXT NOT NULL,retry TEXT NOT NULL,
                name TEXT NOT NULL,relative TEXT NOT NULL,size INTEGER NOT NULL,digest TEXT NOT NULL,created INTEGER NOT NULL,
                bound TEXT,UNIQUE(owner,retry));
            CREATE INDEX IF NOT EXISTS fed_file_usage ON fed_file(node,created);
            CREATE TABLE IF NOT EXISTS fed_upload_rate(node TEXT NOT NULL,created INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS fed_upload_window ON fed_upload_rate(node,created);
            CREATE TABLE IF NOT EXISTS fed_incoming(local TEXT PRIMARY KEY,grant_id TEXT NOT NULL,request TEXT NOT NULL,
                upload TEXT, baseline TEXT, audit_done INTEGER NOT NULL DEFAULT 0,active INTEGER NOT NULL DEFAULT 0, UNIQUE(grant_id,request));
            CREATE TABLE IF NOT EXISTS fed_outbox(id TEXT PRIMARY KEY,remote TEXT NOT NULL,window_id TEXT NOT NULL,body TEXT NOT NULL,
                name TEXT,content BLOB,state TEXT NOT NULL DEFAULT 'pending',next_try INTEGER NOT NULL DEFAULT 0,
                started INTEGER NOT NULL DEFAULT 0,created INTEGER NOT NULL DEFAULT (unixepoch()));
            CREATE TABLE IF NOT EXISTS fed_reply_doc(grant_id TEXT NOT NULL,event_id TEXT NOT NULL,file_id TEXT NOT NULL,PRIMARY KEY(grant_id,event_id));
            CREATE TABLE IF NOT EXISTS fed_mail(seq INTEGER PRIMARY KEY,topic TEXT NOT NULL,kind TEXT NOT NULL,source TEXT NOT NULL,
                target TEXT NOT NULL,label TEXT NOT NULL,body TEXT NOT NULL,created TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP);
            CREATE INDEX IF NOT EXISTS fed_mail_topic ON fed_mail(topic,seq);
            CREATE TABLE IF NOT EXISTS fed_mail_file(seq INTEGER PRIMARY KEY,file_id TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS fed_manual(remote TEXT NOT NULL,id TEXT NOT NULL,topic TEXT NOT NULL,body TEXT NOT NULL,sent INTEGER DEFAULT 0,PRIMARY KEY(remote,id));
            CREATE TABLE IF NOT EXISTS fed_download(remote TEXT NOT NULL,seq INTEGER NOT NULL,doc TEXT NOT NULL,name TEXT NOT NULL,
                next_try INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(remote,seq));
            CREATE INDEX IF NOT EXISTS fed_active_request ON fed_incoming(active) WHERE active>0;
            CREATE INDEX IF NOT EXISTS fed_open_audit ON fed_incoming(audit_done) WHERE baseline IS NOT NULL AND audit_done<2;
            CREATE TRIGGER IF NOT EXISTS fed_release_reader AFTER UPDATE OF online ON windows WHEN NEW.online=0
            BEGIN
                UPDATE fed_incoming SET active=0 WHERE active>0 AND local IN (SELECT id FROM inbox WHERE target=NEW.id);
            END;
            UPDATE fed_incoming SET active=0 WHERE active>0;
            UPDATE fed_outbox SET state='pending',started=2 WHERE state='sending';
            UPDATE fed_remote SET online=0,connected=0;
            UPDATE fed_grant SET streams=0 WHERE streams>0;
            """);
        if (!Read("PRAGMA table_info(fed_incoming)", r => r.GetString(1)).Contains("contact_key"))
            Exec("ALTER TABLE fed_incoming ADD COLUMN contact_key TEXT");
        if (!Read("PRAGMA table_info(fed_return_contact)", r => r.GetString(1)).Contains("sender"))
            Exec("ALTER TABLE fed_return_contact ADD COLUMN sender TEXT");
        if (!Read("PRAGMA table_info(fed_file)",r=>r.GetString(1)).Contains("expires_at"))
            Exec("ALTER TABLE fed_file ADD COLUMN expires_at INTEGER");
        if (!Read("PRAGMA table_info(fed_send_file)",r=>r.GetString(1)).Contains("disk_size"))
            Exec("ALTER TABLE fed_send_file ADD COLUMN disk_size INTEGER");
        if (!Read("PRAGMA table_info(fed_send_file)",r=>r.GetString(1)).Contains("temporary"))
            Exec("ALTER TABLE fed_send_file ADD COLUMN temporary INTEGER NOT NULL DEFAULT 0");
        if (!Read("PRAGMA table_info(fed_return_contact)",r=>r.GetString(1)).Contains("group_name"))
            Exec("ALTER TABLE fed_return_contact ADD COLUMN group_name TEXT");
        if (!Read("PRAGMA table_info(fed_request)", r => r.GetString(1)).Contains("sender"))
            Exec("ALTER TABLE fed_request ADD COLUMN sender TEXT");
        if (!Read("PRAGMA table_info(fed_remote)",r=>r.GetString(1)).Contains("contacts_published"))
            Exec("ALTER TABLE fed_remote ADD COLUMN contacts_published INTEGER NOT NULL DEFAULT 0");
        var remoteColumns=Read("PRAGMA table_info(fed_remote)",r=>r.GetString(1));
        if (!remoteColumns.Contains("group_name")) Exec("ALTER TABLE fed_remote ADD COLUMN group_name TEXT");
        if (!remoteColumns.Contains("engine")) Exec("ALTER TABLE fed_remote ADD COLUMN engine TEXT");
        if (!remoteColumns.Contains("activity")) Exec("ALTER TABLE fed_remote ADD COLUMN activity TEXT");
        if (!remoteColumns.Contains("quota_snapshot"))
            Exec("ALTER TABLE fed_remote ADD COLUMN quota_snapshot TEXT");
        if (!Read("PRAGMA table_info(fed_outbox)", r => r.GetString(1)).Contains("reply_policy"))
            Exec("ALTER TABLE fed_outbox ADD COLUMN reply_policy TEXT");
        if (!Read("PRAGMA table_info(fed_event)", r => r.GetString(1)).Contains("reply_policy"))
            Exec("ALTER TABLE fed_event ADD COLUMN reply_policy TEXT");
        if (!Read("PRAGMA table_info(fed_outbox)", r => r.GetString(1)).Contains("attach_to"))
            Exec("ALTER TABLE fed_outbox ADD COLUMN attach_to TEXT");
        if (!Read("PRAGMA table_info(fed_mail)", r => r.GetString(1)).Contains("reply_to"))
            Exec("ALTER TABLE fed_mail ADD COLUMN reply_to TEXT");
        if (!Read("PRAGMA table_info(inbox)", r => r.GetString(1)).Contains("work_state"))
            Exec("""
                ALTER TABLE inbox ADD COLUMN work_state TEXT;
                ALTER TABLE inbox ADD COLUMN reply_to TEXT;
                ALTER TABLE inbox ADD COLUMN final_reply INTEGER;
                ALTER TABLE fed_event ADD COLUMN final_reply INTEGER;
                ALTER TABLE fed_received ADD COLUMN final_reply INTEGER;
                ALTER TABLE fed_mail ADD COLUMN task_id TEXT;
                ALTER TABLE fed_outbox ADD COLUMN expects_reply INTEGER NOT NULL DEFAULT 1;
                ALTER TABLE fed_manual ADD COLUMN expects_reply INTEGER NOT NULL DEFAULT 1;
                ALTER TABLE fed_request ADD COLUMN expects_reply INTEGER NOT NULL DEFAULT 1;
                ALTER TABLE fed_incoming ADD COLUMN reader_session TEXT;
                CREATE TRIGGER fed_resume_work AFTER UPDATE OF online ON windows WHEN NEW.online=1 AND OLD.online=0
                AND (SELECT value FROM settings WHERE key='peer_reader.'||NEW.id)='1'
                BEGIN
                    UPDATE fed_incoming SET active=2 WHERE local=(
                        SELECT f.local FROM fed_incoming f JOIN inbox i ON i.id=f.local JOIN fed_grant g ON g.id=f.grant_id
                        WHERE i.target=NEW.id AND i.work_state='working' AND i.acknowledged=0
                          AND f.reader_session=NEW.engine||':'||NEW.session AND g.status='approved' AND g.paused=0
                        ORDER BY i.rowid LIMIT 1);
                END;
                CREATE INDEX fed_received_work ON fed_received(remote,request_id,seq) WHERE kind='receipt';
                CREATE TRIGGER fed_delivery_receipt AFTER UPDATE OF state,acknowledged ON inbox
                WHEN NEW.source='peer-mailbox' AND NEW.work_state IS NOT NULL AND (OLD.state<>NEW.state OR OLD.acknowledged<>NEW.acknowledged)
                BEGIN
                    INSERT INTO fed_event(grant_id,id,kind,request_id,body)
                    SELECT f.grant_id,lower(hex(randomblob(16))),'receipt',f.request,
                           'delivery:'||CASE WHEN NEW.acknowledged THEN 'ignored' ELSE NEW.state END
                    FROM fed_incoming f JOIN fed_grant g ON g.id=f.grant_id
                    WHERE f.local=NEW.id AND g.status='approved' AND g.paused=0;
                END;
                """);
        Exec("CREATE INDEX IF NOT EXISTS fed_mail_task_topic ON fed_mail(task_id,topic)");
    }

    internal string? Setting(string key) =>
        ReadSnapshot(() => new SettingRepository(Db).Setting(key));

    internal List<string> RtcRooms() =>
        ReadSnapshot(() => new RtcBindingRepository(Db).RtcRooms());

    internal void DeleteRtcRoom(string id) =>
        Atomic(() => new RtcBindingRepository(Db).DeleteRtcRoom(id));

    internal void RevokeRtcRemote(string room,bool group,string id) =>
        Atomic(() => new RtcBindingRepository(Db).RevokeRtcRemote(room, group, id));

    internal string AuthorizeRtcBinding(string token,string node,string window,string? group) =>
        ReadSnapshot(() => new RtcBindingRepository(Db).AuthorizeRtcBinding(token, node, window, group));

    internal bool RtcBindingActive(string room,bool host,bool group,string id) =>
        ReadSnapshot(() => new RtcBindingRepository(Db).RtcBindingActive(room, host, group, id));

    internal void SetSetting(string key, string value) =>
        Atomic(() => new SettingRepository(Db).SetSetting(key, value));

    internal FederationNode FederationNode() =>
        ReadSnapshot(() => new PeerAccessRepository(Db).FederationNode());

    internal void SetFederationNode(string name, string? ip, string? publicEndpoint = null) =>
        Atomic(() => new FederationNodeRepository(Db).SetFederationNode(name, ip, publicEndpoint));

    internal (string Token, string Permission)? Share(string id) =>
        ReadSnapshot(() => new PeerAccessRepository(Db).Share(id));

    internal void SetShare(string id, ShareSettings input) =>
        Atomic(() => new PeerGrantRepository(Db).SetShare(id, input));

    private PeerGrant Grant(string id) =>
        ReadSnapshot(() => new PeerAccessRepository(Db).Grant(id));

    internal FederationSummary FederationSummary() =>
        ReadSnapshot(() => new FederationNodeRepository(Db).FederationSummary());

    internal void ShowExternalApproval(string grant, string id) =>
        Atomic(() => new PeerGrantRepository(Db).ShowExternalApproval(grant, id));

    internal void ReviewDialogShown(string id) =>
        Atomic(() => new PeerGrantRepository(Db).ReviewDialogShown(id));

    internal void DecidePeer(string id, PeerDecision decision) =>
        Atomic(() => new PeerGrantRepository(Db).DecidePeer(id, decision));

    internal PeerSession ApplyPeer(string shareToken, string node, string name, string ip, PeerApplication input)
    {
        if (!FederationPolicy.IsSecret(input.Claim)) throw new FederationException(400, "invalid_claim");
        string purpose = WorkbenchInput.Text(input.Purpose, "申请用途", 300);
        string id = "";
        Atomic(() =>
        {
            string window = Read("""
                SELECT s.window_id FROM fed_share s JOIN windows w ON w.id=s.window_id AND w.closed=0
                JOIN topics t ON t.id=w.topic_id AND t.leader_window_id=w.id AND t.status='active' WHERE s.token=$p0
                """, r => r.GetString(0), shareToken).SingleOrDefault() ?? throw new FederationException(403, "invalid_share");
            if (node == Setting("node_id")) throw new FederationException(409, "self_pair");
            string claim = Hash(input.Claim);
            id = Read("SELECT id FROM fed_grant WHERE window_id=$p0 AND node=$p1 AND claim_hash=$p2", r => r.GetString(0), window, node, claim).SingleOrDefault() ?? "";
            if (id.Length != 0) return;
            id = Guid.NewGuid().ToString("N");
            if (Exec("INSERT OR IGNORE INTO fed_grant(id,window_id,node,name,ip,purpose,status,claim_hash) VALUES($p0,$p1,$p2,$p3,$p4,$p5,'pending',$p6)",
                id, window, node, name, ip, purpose, claim) != 1) throw new FederationException(409, "pair_exists");
            var target = Window(window);
            Mail(target.TopicId,"application",id,window,name+"#"+node[..8],
                $"{name} 申请与你的 @{target.Name} 协作。\n用途：{purpose}");
        });
        // POST 响应丢失后重试时，审批可能已经完成；用原有申请凭据恢复同一个授权。
        return ClaimPeer(input.Claim, node);
    }

    internal PeerSession ClaimPeer(string claim, string node) =>
        Atomic(() => new PeerGrantRepository(Db).ClaimPeer(claim, node));

    internal void WithdrawAgentCollaboration(string claim,string node) =>
        Atomic(() => new PeerGrantRepository(Db).WithdrawAgentCollaboration(claim, node));

    internal string AuthorizePeer(string token, string node) =>
        ReadSnapshot(() => new PeerAccessRepository(Db).AuthorizePeer(token, node));

    internal PeerSession PeerStatus(string token, string node) =>
        ReadSnapshot(() => new PeerAccessRepository(Db).PeerStatus(token, node));

    internal bool OpenPeerStream(string id) =>
        Atomic(() => new FederationNodeRepository(Db).OpenPeerStream(id));

    internal void ClosePeerStream(string id) =>
        Atomic(() => new FederationNodeRepository(Db).ClosePeerStream(id));

    internal object AcceptPeerMessage(string token, string node, string name, PeerMessage input, Action changed)
    {
        string id = WorkbenchInput.Id(input.Id), body = WorkbenchInput.Text(input.Text, "消息", 8000);
        string? sender = input.SenderKey == null ? null : WorkbenchInput.Id(input.SenderKey);
        input = input with { Id = id, UploadId = input.UploadId == null ? null : WorkbenchInput.Id(input.UploadId) };
        if (input.AttachmentIds?.Length > 20) throw new FederationException(400, "too_many_attachments");
        if (input.AttachmentIds != null) input = input with { AttachmentIds = input.AttachmentIds.Select(WorkbenchInput.Id).Distinct().ToArray() };
        if (input.AttachTo != null)
        {
            if (input.AttachmentIds is not { Length: > 0 } || input.UploadId != null)
                throw new FederationException(400, "attachments_required");
            object? result = null;
            Atomic(() =>
            {
                var grant = Grant(UploadOwner(token, node));
                result = ReceiveSupplement(grant, input, sender);
            });
            changed();
            return result!;
        }
        FederationException? denied = null;
        string permission = "";
        bool inserted = false;
        Atomic(() =>
        {
            var grant = Grant(AuthorizePeer(token, node));
            permission = grant.PermissionMode;
            if (grant.Paused) denied = new(403, "peer_paused");
            if (denied == null)
            {
                var prior = Read("SELECT body,permission,expects_reply,sender FROM fed_request WHERE grant_id=$p0 AND id=$p1",
                    r => (Body:r.GetString(0),Permission:r.GetString(1),ExpectsReply:r.GetBoolean(2),Sender:Optional(r,3)), grant.Id, id);
                if (prior.Count != 0)
                {
                    var upload = Read("SELECT upload FROM fed_incoming WHERE grant_id=$p0 AND request=$p1", r => Optional(r, 0), grant.Id, id).SingleOrDefault();
                    var original = prior[0];
                    if (original.Body != body || upload != input.UploadId || original.ExpectsReply!=input.ExpectsReply ||
                        (original.Sender != null && original.Sender != sender)) throw new FederationException(409, "message_id_conflict");
                    var files = Read("SELECT file FROM fed_attachment WHERE dispatch=$p0 AND original=$p0 AND local=(SELECT local FROM fed_incoming WHERE grant_id=$p1 AND request=$p0) ORDER BY file",
                        r => r.GetString(0), id, grant.Id);
                    if (!files.SequenceEqual((input.AttachmentIds ?? []).Order(StringComparer.Ordinal)))
                        throw new FederationException(409, "message_id_conflict");
                    permission = original.Permission;
                    return;
                }
                // 撤权仅拦截新请求。已受理且内容相符的重试可取回原确认，不重复扣额或投递。
                if (Read("SELECT 1 FROM fed_denied_sender WHERE grant_id=$p0 AND ($p1 IS NULL OR sender=$p1) LIMIT 1",
                    r=>true,grant.Id,sender).Any()) throw new FederationException(403,"agent_permission_removed");
                if (grant.QuotaLimit is int limit && grant.Used >= limit)
                    denied = new(429, "quota_exceeded", new { error = "quota_exceeded", quotaMode = grant.QuotaMode, used = grant.Used, limit, resetAt = grant.ResetAt });
            }
            if (denied != null)
            {
                Exec("UPDATE fed_grant SET blocked=blocked+1 WHERE id=$p0", grant.Id);
                Mail(Window(grant.WindowId).TopicId, "blocked", "peer-mailbox", grant.WindowId, grant.NodeName, denied.Message);
                return;
            }
            ChargePeerQuota(grant,name);
            Exec("INSERT INTO fed_request(grant_id,id,body,permission,expects_reply,sender) VALUES($p0,$p1,$p2,$p3,$p4,$p5)", grant.Id, id, body, permission,input.ExpectsReply,sender);
            if (input.UploadId != null && !grant.AllowUpload) throw new FederationException(403, "upload_disabled");
            QueuePeerRequest(grant, input, body);
            Exec("INSERT INTO fed_event(grant_id,id,kind,request_id,body) VALUES($p0,$p1,'receipt',$p1,'accepted')", grant.Id, id);
            Exec("INSERT INTO fed_event(grant_id,id,kind,request_id,body) VALUES($p0,lower(hex(randomblob(16))),'receipt',$p1,'work:queued')", grant.Id, id);
            inserted = true;
        });
        if (denied != null || inserted) changed();
        if (denied != null) throw denied;
        return new { id, status = "accepted", permissionMode = permission };
    }

    private void ChargePeerQuota(PeerGrant grant,string name) =>
        Atomic(() => new PeerMessageRepository(Db).ChargePeerQuota(grant, name));

    private void RecordPeerReply(string grant, PeerMessage input) =>
        Atomic(() => new PeerMessageRepository(Db).RecordPeerReply(grant, input));

    internal List<PeerEvent> PeerEvents(string grant, long after, bool acceptsContacts, bool acceptsRemoval, bool acceptsHumanChat) =>
        ReadSnapshot(() => new PeerAccessRepository(Db).PeerEvents(grant, after, acceptsContacts, acceptsRemoval, acceptsHumanChat));
}
