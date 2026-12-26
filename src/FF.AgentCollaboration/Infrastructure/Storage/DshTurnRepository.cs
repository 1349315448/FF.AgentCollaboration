using FF.AgentCollaboration.Domain;
using static FF.AgentCollaboration.Infrastructure.Storage.LocalState;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed class DshTurnRepository(StoreSession db)
{
    // One successful end-turn marker per window. A failed or interrupted submission leaves no marker.
    internal bool BeginDshTurn(AgentWindow window)
    {
        return db.Exec("DELETE FROM settings WHERE key=$p0 AND value=$p1",
            "dsh-ended:"+window.Id,window.Session)==1;
    }

    internal void EndDshTurn(string grant,string session) => db.Exec("""
        INSERT OR REPLACE INTO settings(key,value)
        SELECT 'dsh-ended:'||id,session FROM windows
        WHERE grant_hash=$p0 AND closed=0 AND online=1 AND engine='dsh' AND session=$p1
        """,WindowRepository.Hash(grant),session);

    internal bool CanSeparateDshTask(AgentWindow w,string? id)
    {
        if(new PeerAccessRepository(db).DedicatedReader(w.Id)) return false;
        if(id!=null && !db.Read("""
            SELECT 1 FROM inbox i WHERE i.id=$p0 AND i.target=$p1 AND i.topic_id=$p2
              AND i.state='writing' AND i.native_offer='claimed' AND i.reply_to IS NULL
              AND i.retry_count=0 AND i.document=0 AND i.document_ref IS NULL AND i.files='[]'
              AND (i.source IN ('workbench-user','workbench-pane-user') OR
                   EXISTS(SELECT 1 FROM windows s WHERE s.id=i.source AND s.topic_id=$p2 AND s.closed=0))
              AND NOT EXISTS (SELECT 1 FROM chat_delivery d JOIN chat_post p ON p.id=d.post
                WHERE d.id=i.id AND (p.reply_to IS NOT NULL OR p.topic<>$p2 OR p.forwarded_from IS NOT NULL))
            """,_=>true,id,w.Id,w.TopicId).Any()) return false;
        return !db.Read($"""
            SELECT 1 FROM user_confirmations WHERE requester=$p0 AND status IN ('pending','running')
            UNION ALL SELECT 1 FROM inbox i WHERE i.id IS NOT $p1 AND i.acknowledged=0
              AND i.state IN ('pending','writing','delivery_uncertain','delivered')
              AND coalesce(i.work_state,'') NOT IN ('completed','replied')
              AND ((i.target=$p0 AND (i.state<>'delivered' OR i.work_state IN ('working','replying','need_info')
                    OR (i.source<>'workbench-pane-user' AND {InterruptRepository.ExpectsInterruptReply})))
                OR (i.source=$p0 AND {InterruptRepository.ExpectsInterruptReply}))
            LIMIT 1
            """,_=>true,w.Id,id).Any();
    }
}
