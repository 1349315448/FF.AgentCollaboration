using FF.AgentCollaboration.Domain;
using FF.AgentCollaboration.Infrastructure.Files;

namespace FF.AgentCollaboration.Infrastructure.Storage;

internal sealed partial class WorkbenchStore
{
    private void InitializePluginConfirmations() => Exec("""
        CREATE TABLE IF NOT EXISTS plugin_confirmation_archives(
            confirmation_id TEXT PRIMARY KEY, archive BLOB NOT NULL
        );
        """);

    // 由 RequestUserConfirmation 的事务保存。限制待确认的快照总量，完成或拒绝即释放。
    internal void StagePluginConfirmation(string id,byte[] archive)
    {
        Exec("""
            DELETE FROM plugin_confirmation_archives WHERE NOT EXISTS(
                SELECT 1 FROM user_confirmations c JOIN topics t ON t.id=c.topic
                JOIN windows w ON w.id=c.requester AND w.topic_id=c.topic
                WHERE c.id=confirmation_id AND c.status='pending' AND t.status='active'
                  AND t.deleted_at IS NULL AND w.closed=0)
            """);
        if(Read("SELECT count(*) FROM plugin_confirmation_archives",row=>row.GetInt32(0)).Single()>=8)
            throw new WorkbenchError("待确认的插件安装达到上限，请先处理已有卡片",WorkbenchFailure.Conflict);
        Exec("INSERT INTO plugin_confirmation_archives VALUES($p0,$p1)",id,archive);
    }

    internal byte[] PluginConfirmationArchive(string id) =>
        Read("SELECT archive FROM plugin_confirmation_archives WHERE confirmation_id=$p0",
            row=>row.GetFieldValue<byte[]>(0),id).SingleOrDefault()
        ?? throw new WorkbenchError("插件安装快照已释放，请重新发起申请",WorkbenchFailure.Conflict);

    internal UserConfirmation CompletePluginCard(string topic,string id,UserConfirmationDecision decision,
        Func<UserConfirmation,UserConfirmationResult> confirm,Action requirePage)
    {
        UserConfirmation finished=default!;
        Atomic(()=>{
            requirePage();
            var card=ClaimConfirmationCore(topic,id);
            if(!PluginConfirmation.Handles(card.Request.Kind)) throw new WorkbenchError("此卡片不能管理插件");
            decision.Resolve(card.Request);
            finished=decision.Decision=="reject"
                ? FinishConfirmationCore(card,"rejected",new("用户已拒绝"))
                : FinishConfirmationCore(card,"completed",confirm(card));
            Exec("DELETE FROM plugin_confirmation_archives WHERE confirmation_id=$p0",id);
        });
        return finished;
    }

    internal bool IsPluginAttachment(AgentWindow caller,string path)
    {
        var posted=Read("""
            SELECT p.id,cast(f.key AS TEXT) FROM chat_post p JOIN json_each(p.files) f
            WHERE p.topic=$p0 AND f.value=$p1 LIMIT 1
            """,row=>(Message:row.GetString(0),Key:row.GetString(1)),caller.TopicId,path).SingleOrDefault();
        if(posted.Message!=null) return ProjectFolders.Same(ChatFile(caller.TopicId,posted.Message,posted.Key).Path,path);
        return Read("""
            SELECT 1 FROM inbox i JOIN json_each(i.files) f
            WHERE i.topic_id=$p0 AND i.target=$p1 AND i.source=$p2 AND i.state<>'cancelled' AND f.value=$p3 LIMIT 1
            """,row=>row.GetInt32(0),caller.TopicId,caller.Id,InboxItem.PaneUser,path).Count!=0;
    }
}
