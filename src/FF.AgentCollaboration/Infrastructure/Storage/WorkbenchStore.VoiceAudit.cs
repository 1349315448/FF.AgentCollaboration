using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializeVoiceAudit()
    {
        Exec("""
        CREATE TABLE IF NOT EXISTS voice_audit(
          trace_id TEXT PRIMARY KEY,device_id TEXT NOT NULL,mode TEXT NOT NULL CHECK(mode IN ('ptt','continuous')),
          scope TEXT NOT NULL,tool_name TEXT NOT NULL,target_topic_id TEXT,target_recipient_id TEXT,confirm_card_id TEXT,
          outcome TEXT NOT NULL CHECK(outcome IN ('executed','cancelled','expired','blocked','quota_exhausted','rate_limited','error')),
          duration_ms INTEGER NOT NULL,timestamp_utc TEXT NOT NULL)
        """);
        if(!Read("PRAGMA table_info(voice_audit)",r=>r.GetString(1)).Contains("reason"))
            Exec("ALTER TABLE voice_audit ADD COLUMN reason TEXT");
    }

    internal void ClearVoiceHistory()=>Exec("DELETE FROM voice_audit");

    internal void RecordVoice(VoiceAudit a)=>Exec("""
        INSERT INTO voice_audit VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p9,$p10,$p11)
        """,a.TraceId,a.DeviceId,a.Mode,a.Scope,a.ToolName,a.TargetTopicId,a.TargetRecipientId,
            a.ConfirmCardId,a.Outcome,a.DurationMs,a.TimestampUtc,a.Reason);

    internal List<VoiceAudit> VoiceHistory(int limit)=>Read("""
        SELECT * FROM voice_audit ORDER BY rowid DESC LIMIT $p0
        """,r=>new VoiceAudit(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),
            r.IsDBNull(5)?null:r.GetString(5),r.IsDBNull(6)?null:r.GetString(6),r.IsDBNull(7)?null:r.GetString(7),
            r.GetString(8),r.GetInt64(9),r.GetString(10),Optional(r,11)),Math.Clamp(limit,1,100));

    internal long VoiceMessageCount(string topic)=>Read("SELECT count(*) FROM chat_post WHERE topic=$p0",
        r=>r.GetInt64(0),topic).Single();
}
