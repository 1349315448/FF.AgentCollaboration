using System.Text.Json;
using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class GroupReceiptRepository(StoreSession db)
{
    internal GroupReceipt[] GroupReceipts(string link,string[] ids)
    {
        if (ids is not {Length:<=24}) throw new FederationException(400,"invalid_group_receipts");
        return db.Read("""
            SELECT m.id,CASE WHEN i.acknowledged THEN 'ignored'
                WHEN i.id IS NOT NULL AND i.state NOT IN ('pending','writing') THEN i.state ELSE m.delivery END,i.work_state
            FROM fed_group_mail m LEFT JOIN inbox i ON i.id=m.inbox
            WHERE m.link=$p0 AND m.incoming=1 AND m.id IN (SELECT value FROM json_each($p1))
            """,r=>new GroupReceipt(r.GetString(0),r.GetString(1),Optional(r,2)),link,GroupRosterRepository.GroupEncode(ids.Select(WorkbenchInput.Id))).ToArray();
    }

    internal string? GroupPacketDenial(GroupRosterRepository.GroupLink link,PeerGrant grant,GroupPacket packet)
    {
        if (link.MemberMode=="client" && (packet.ReplyTo==null || packet.ExpectsReply ||
            !db.Read("""
                SELECT 1 FROM fed_group_mail WHERE link=$p0 AND id=$p1 AND incoming=0 AND checked>0
                AND sender IS $p2 AND target IS $p3 AND delivery IN ('pending','accepted','delivered','delivery_uncertain')
                AND json_extract(packet,'$.replyTo') IS NULL
                """,_=>true,link.Id,packet.ReplyTo,packet.Recipient,packet.Sender).Any())) return "blocked";
        if (!GroupCanReceive(link,grant,packet.Sender,packet.Recipient)) return "blocked";
        if (packet.Files is not {Length:<=20} || packet.Files.Any(file=>file==null) ||
            packet.Files.Select(file=>file.Id).Distinct().Count()!=packet.Files.Length)
            throw new FederationException(400,"invalid_group_files");
        if (packet.Files.Length>0 && !grant.GroupAllowsUpload) return "upload_disabled";
        if (!grant.CommandAuthorized && grant.QuotaLimit is int limit && grant.Used>=limit && packet.ReplyTo==null) return "quota_exceeded";
        return null;
    }

    internal bool GroupCanReceive(GroupRosterRepository.GroupLink link,PeerGrant grant,string? sender,string? recipient)
    {
        var roster=new GroupRosterRepository(db).LocalGroupRoster(link,grant);
        return roster.Active && link.RemoteStatus=="approved" && link.Remote.Active &&
            (sender==null || link.Remote.Members.Any(member=>member.Id==sender)) &&
            (recipient==null || roster.Members.Any(member=>member.Id==recipient));
    }

    internal string? OutboundGroupDenial(GroupRosterRepository.GroupLink link,GroupRoster local,GroupPacket packet)
    {
        if (link.Remote.RepliesOnly && packet.ReplyTo==null) return "blocked";
        if (!local.Active || link.RemoteStatus!="approved" || !link.Remote.Active ||
            packet.Sender!=null && !local.Members.Any(member=>member.Id==packet.Sender) ||
            packet.Recipient!=null && !link.Remote.Members.Any(member=>member.Id==packet.Recipient)) return "blocked";
        return packet.Files.Length>0 && !link.RemoteUpload ? "upload_disabled" : null;
    }

    internal GroupPacket? GroupQueued(GroupRosterRepository.GroupLink link,GroupRoster local)
    {
        var queued=db.Read("""
            SELECT packet FROM fed_group_mail WHERE link=$p0 AND incoming=0 AND delivery='pending' ORDER BY rowid LIMIT 8
            """,r=>GroupRosterRepository.GroupDecode<GroupPacket>(r.GetString(0)),link.Id);
        foreach(var packet in queued)
        {
            if (OutboundGroupDenial(link,local,packet) is string denied)
            {
                ApplyGroupReceipts(link.Id,[new(packet.Id,denied,null)]);
                continue;
            }
            if (db.Exec("""
                UPDATE fed_group_mail SET checked=unixepoch()
                WHERE id=$p0 AND link=$p1 AND incoming=0 AND delivery='pending'
                """,packet.Id,link.Id)==1) return packet;
        }
        return null;
    }

    internal string[] GroupTracking(string link)
    {
        var ids=db.Read("""
            SELECT id FROM fed_group_mail WHERE link=$p0 AND incoming=0
            AND (delivery IN ('accepted','delivery_uncertain') OR
                 (delivery='delivered' AND work IN ('queued','working','need_info')))
            ORDER BY checked,rowid LIMIT 12
            """,r=>r.GetString(0),link).ToArray();
        if (ids.Length>0) db.Exec("""
            UPDATE fed_group_mail SET checked=unixepoch() WHERE id IN (SELECT value FROM json_each($p0))
            """,GroupRosterRepository.GroupEncode(ids));
        return ids;
    }

    internal bool ApplyGroupReceipts(string link,GroupReceipt[] receipts)
    {
        if (receipts is not {Length:<=25}) throw new FederationException(400,"invalid_group_receipts");
        bool changed=false;
        foreach(var receipt in receipts)
        {
            if (receipt==null || receipt.Delivery is not ("accepted" or "delivered" or "ignored" or "delivery_uncertain" or
                 "blocked" or "upload_disabled" or "quota_exceeded" or "attachment_failed") ||
                receipt.Work is not (null or "queued" or "working" or "replying" or "need_info" or "completed" or "replied"))
                throw new FederationException(400,"invalid_group_receipt");
            var id=WorkbenchInput.Id(receipt.Id);
            if (db.Exec("""
                UPDATE fed_group_mail SET delivery=$p2,work=$p3 WHERE id=$p0 AND link=$p1 AND incoming=0
                AND delivery IN ('pending','accepted','delivered','delivery_uncertain')
                AND (delivery!='delivered' OR $p2='delivered')
                AND (work IS NULL OR work NOT IN ('completed','replied') OR work IS $p3)
                AND (delivery!=$p2 OR work IS NOT $p3)
                """,id,link,receipt.Delivery,receipt.Work)>0)
            {
                changed=true;
                db.Exec("DELETE FROM fed_send_file WHERE dispatch=$p0",id);
            }
        }
        return changed;
    }
}
