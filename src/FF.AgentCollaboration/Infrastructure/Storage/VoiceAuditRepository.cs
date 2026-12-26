using FF.AgentCollaboration.Domain;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class VoiceAuditRepository(StoreSession db)
{
    internal void ClearVoiceHistory()=>db.Exec("DELETE FROM voice_audit");

    internal void RecordVoice(VoiceAudit a)=>db.Exec("""
        INSERT INTO voice_audit VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p9,$p10,$p11)
        """,a.TraceId,a.DeviceId,a.Mode,a.Scope,a.ToolName,a.TargetTopicId,a.TargetRecipientId,
            a.ConfirmCardId,a.Outcome,a.DurationMs,a.TimestampUtc,a.Reason);

    internal List<VoiceAudit> VoiceHistory(int limit)=>db.Read("""
        SELECT * FROM voice_audit ORDER BY rowid DESC LIMIT $p0
        """,r=>new VoiceAudit(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),
            r.IsDBNull(5)?null:r.GetString(5),r.IsDBNull(6)?null:r.GetString(6),r.IsDBNull(7)?null:r.GetString(7),
            r.GetString(8),r.GetInt64(9),r.GetString(10),Optional(r,11)),Math.Clamp(limit,1,100));

    internal long VoiceMessageCount(string topic)=>db.Read("SELECT count(*) FROM chat_post WHERE topic=$p0",
        r=>r.GetInt64(0),topic).Single();
}
