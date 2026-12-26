using System.Security.Cryptography;
using FF.AgentCollaboration.Domain;
using Microsoft.Data.Sqlite;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class PeerGrantRepository(StoreSession db)
{
    internal void SetShare(string id, ShareSettings input)
    {
        var window = new WindowRepository(db).Window(id);
        input.Validate();
        if (input.Enabled) new ChatRouteRepository(db).RequireExternalLeader(window);
        bool current = new PeerAccessRepository(db).DedicatedReader(id), restricted = input.RestrictedTerminal(current);
        if (restricted != current)
        {
            if (window.Online) throw new WorkbenchError("终端状态已变化，请重新确认重启", WorkbenchFailure.Conflict);
            new SettingRepository(db).SetSetting("peer_reader." + id, restricted ? "1" : "0");
        }
        if (!input.Enabled)
        {
            DisableAgentSharing(id);
            return;
        }
        db.Exec("""
            INSERT INTO fed_share VALUES($p0,$p1,$p2) ON CONFLICT(window_id) DO UPDATE SET
            token=CASE WHEN $p3 THEN excluded.token ELSE token END,permission=excluded.permission
            """, id, WindowRepository.NewGrant(), input.PermissionMode, input.Rotate);
        if (input.PermissionMode == "read_only")
        {
            foreach (var grant in db.Read("SELECT id FROM fed_grant WHERE window_id=$p0 AND kind='agent' AND permission='read_write'", r => r.GetString(0), id)) new PeerMailRepository(db).WithdrawPeerInbox(grant);
            db.Exec("UPDATE fed_grant SET permission='read_only' WHERE window_id=$p0 AND kind='agent'", id);
        }
    }

    internal void DisableAgentSharing(string id)
    {
        foreach (var pending in db.Read("SELECT id FROM fed_grant WHERE window_id=$p0 AND kind='agent' AND status='pending'", r => r.GetString(0), id))
            ClearPeerReview(pending);
        foreach (var grant in db.Read($"SELECT {PeerAccessRepository.GrantFields} FROM fed_grant WHERE window_id=$p0 AND kind='agent' AND status='approved'",PeerAccessRepository.GrantView,id))
        {
            RecordAgentRevocation(grant,false);
            new PeerMailRepository(db).WithdrawPeerInbox(grant.Id);
        }
        db.Exec("DELETE FROM fed_share WHERE window_id=$p0", id);
        db.Exec("UPDATE fed_grant SET status='revoked',token_hash=NULL,salt=NULL WHERE window_id=$p0 AND kind='agent' AND status IN ('approved','pending')", id);
    }

    internal void ShowExternalApproval(string grant, string id)
    {
        var window = new WindowRepository(db).Caller(grant);
        if (!db.Read("SELECT 1 FROM fed_grant WHERE id=$p0 AND window_id=$p1 AND kind='agent' AND status='pending'",
            _ => true, WorkbenchInput.Id(id), window.Id).Any())
            throw new WorkbenchError("当前 Agent 无此待审外协申请", WorkbenchFailure.Forbidden);
        db.Exec("INSERT OR IGNORE INTO fed_review_dialog VALUES($p0)", id);
    }

    internal void ReviewDialogShown(string id) =>
        db.Exec("DELETE FROM fed_review_dialog WHERE application=$p0", WorkbenchInput.Id(id));

    private void ClearPeerReview(string id)
    {
        ReviewDialogShown(id);
        db.Exec("UPDATE inbox SET acknowledged=1,wake_requested=0 WHERE id=$p0 AND source='collaboration-system'", id);
    }

    internal void DecidePeer(string id, PeerDecision decision)
    {
        if (!db.Read("SELECT 1 FROM fed_grant WHERE id=$p0 AND kind='agent'",r=>true,id).Any())
            throw new FederationException(404,"unknown_agent_grant");
        var grant = new PeerAccessRepository(db).Grant(id);
        var share = new PeerAccessRepository(db).Share(grant.WindowId) ?? throw new FederationException(409, "sharing_disabled");
        new WindowRepository(db).Window(grant.WindowId);
        if (grant.Status == "pending" && decision.Action is "approve" or "reject")
            ClearPeerReview(id);
        if (decision.Action is "reject" or "revoke")
        {
            string before = decision.Action == "reject" ? "pending" : "approved";
            if (grant.Status != before) throw new FederationException(409, "invalid_transition");
            if (before=="approved") RecordAgentRevocation(grant,false);
            new PeerMailRepository(db).WithdrawPeerInbox(id);
            db.Exec("UPDATE fed_grant SET status=$p1,salt=NULL,token_hash=NULL WHERE id=$p0", id, before == "pending" ? "rejected" : "revoked");
            return;
        }
        new ChatRouteRepository(db).RequireExternalLeader(new WindowRepository(db).Window(grant.WindowId));
        bool approve = decision.Action == "approve";
        if (!(approve && grant.Status == "pending" || decision.Action == "configure" && grant.Status == "approved"))
            throw new FederationException(409, "invalid_transition");
        CheckPeerPolicy(decision,share.Permission);
        if (decision.Paused || grant.PermissionMode == "read_write" && decision.PermissionMode == "read_only") new PeerMailRepository(db).WithdrawPeerInbox(id);
        SavePeerPolicy(id,decision);
    }

    internal static void CheckPeerPolicy(PeerDecision decision,string permission)
    {
        FederationPolicy.Permission(decision.PermissionMode, decision.ConfirmWrite);
        if (decision.PermissionMode == "read_write" && permission != "read_write") throw new FederationException(403, "window_read_only");
        if (decision.QuotaMode is not ("daily" or "hourly" or "total" or "unlimited") ||
            decision.QuotaMode != "unlimited" && decision.QuotaLimit is not > 0) throw new WorkbenchError("请选择有效的次数配额");
    }

    internal void SavePeerPolicy(string id,PeerDecision decision,bool commandAuthorized=false) =>
        db.Exec("""
            UPDATE fed_grant SET status='approved',salt=coalesce(salt,$p1),permission=$p2,quota=$p3,quota_limit=$p4,
            paused=$p5,upload=$p6,total=CASE WHEN $p7 THEN 0 ELSE total END,command_authorized=$p8 WHERE id=$p0
            """, id, WindowRepository.NewGrant(), decision.PermissionMode, decision.QuotaMode, decision.QuotaMode == "unlimited" ? null : decision.QuotaLimit,
            decision.Paused, decision.AllowUpload, decision.ResetTotal && decision.QuotaMode == "total",commandAuthorized);

    // 申请凭据只用于本人轮询；审批后用独立随机盐派生可重取的 PeerToken，普通授权入口只认其哈希。
    internal PeerSession ClaimPeer(string claim, string node)
    {
        PeerSession session = null!;
        var match = db.Read("SELECT id,salt FROM fed_grant WHERE claim_hash=$p0 AND node=$p1 AND kind='agent'", r => (r.GetString(0), Optional(r, 1)), WindowRepository.Hash(claim), node);
        if (match.Count != 1) throw new FederationException(403, "invalid_claim");
        var (id, salt) = match[0];
        string? token = null;
        if (salt != null)
        {
            token = Convert.ToHexString(HMACSHA256.HashData(Convert.FromHexString(salt), Convert.FromHexString(claim)));
            db.Exec("UPDATE fed_grant SET token_hash=$p1 WHERE id=$p0 AND token_hash IS NULL", id, WindowRepository.Hash(token));
        }
        session = new PeerAccessRepository(db).Session(id, token);
        return session;
    }

    private void RecordAgentRevocation(PeerGrant grant,bool remote)
    {
        var target=db.Read("SELECT topic_id,name FROM windows WHERE id=$p0",r=>(Topic:r.GetString(0),Name:r.GetString(1)),grant.WindowId).SingleOrDefault();
        if(target.Topic==null) return;
        string text=remote?$"{grant.NodeName} 已移除与 @{target.Name} 的协作。":$"已关闭 {grant.NodeName} 与 @{target.Name} 的协作权限。";
        new PeerMailRepository(db).Mail(target.Topic,"permission",grant.Id,InboxItem.ChatUser,remote?grant.NodeName:"协作平台",text);
    }

    internal void WithdrawAgentCollaboration(string claim,string node)
    {
        string id=db.Read("SELECT id FROM fed_grant WHERE claim_hash=$p0 AND node=$p1 AND kind='agent'",r=>r.GetString(0),WindowRepository.Hash(claim),node)
            .SingleOrDefault() ?? throw new FederationException(403,"invalid_claim");
        var grant=new PeerAccessRepository(db).Grant(id);
        if(grant.Status is not ("approved" or "pending")) return;
        if(grant.Status=="approved") RecordAgentRevocation(grant,true);
        ClearPeerReview(id);
        new PeerMailRepository(db).WithdrawPeerInbox(id);
        db.Exec("UPDATE fed_grant SET status='revoked',salt=NULL,token_hash=NULL WHERE id=$p0",id);
    }
}
