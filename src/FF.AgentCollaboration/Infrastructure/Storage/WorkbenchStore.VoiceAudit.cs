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

    internal void ClearVoiceHistory() =>
        Atomic(() => new VoiceAuditRepository(Db).ClearVoiceHistory());

    internal void RecordVoice(VoiceAudit a) =>
        Atomic(() => new VoiceAuditRepository(Db).RecordVoice(a));

    internal List<VoiceAudit> VoiceHistory(int limit) =>
        ReadSnapshot(() => new VoiceAuditRepository(Db).VoiceHistory(limit));

    internal long VoiceMessageCount(string topic) =>
        ReadSnapshot(() => new VoiceAuditRepository(Db).VoiceMessageCount(topic));
}
