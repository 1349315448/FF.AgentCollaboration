using FF.AgentCollaboration.Domain;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializeTaskGuidance()
    {
        if (!Read("PRAGMA table_info(inbox)",row=>row.GetString(1)).Contains("guidance_shown"))
            Exec("ALTER TABLE inbox ADD COLUMN guidance_shown INTEGER NOT NULL DEFAULT 0");
    }

    internal bool MarkTaskGuidance(string grant,AgentWindow window,string id) => Exec("""
        UPDATE inbox SET guidance_shown=1 WHERE id=$p0 AND target=$p1 AND topic_id=$p2
            AND state='writing' AND acknowledged=0 AND guidance_shown=0
            AND EXISTS(SELECT 1 FROM windows w WHERE w.id=inbox.target AND w.topic_id=inbox.topic_id
                AND w.grant_hash=$p3 AND w.closed=0 AND w.online=1)
        """,id,window.Id,window.TopicId,Hash(grant))==1;
}
